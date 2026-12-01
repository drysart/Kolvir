# HDR working space spike — measured results

Run 2026-12-01 12:27:05 -05:00 on WIN11AIDEV, SkiaSharp 4.154.0.0, .NET 10.0.14.

## 1. Capability probe

### 1.1 What the pinned SkiaSharp can express

| API the brief names | Present in SkiaSharp 4.154.0 | Behaviour measured |
|---|---|---|
| `SKColorSpace.CreateRgb` | yes | non-null, tagged |
| `SKColorSpaceTransferFn.Pq()` | yes | accepted; created space `GammaIsLinear`=False, `IsSrgb`=False, `IsNumericalTransferFunction`=False |
| `SKColorSpaceTransferFn.Linear()` | yes | accepted; created space `GammaIsLinear`=True, `IsSrgb`=False |
| `SKColorSpaceTransferFn.Srgb()` | yes | present; used only as a comparison, not as a candidate |
| `SKColorSpaceXyz.Rec2020()` | yes | PQ space round-trips to XYZ `(0.6735,0.2790,-0.0019)(0.1657,0.6753,0.0300)(0.1251,0.0456,0.7972)`; equals `SKColorSpaceXyz.Rec2020` = True |
| `SKColorSpaceXyz.ToColorSpaceXyz()` | yes | the readback used above; there is no `ToXYZD50()` in this version, and it is not needed because `Rec2020()` is expressible directly |
| `SKColorType.Rgba1010102` | yes | Rgba1010102 |
| `SKColorType.RgbaF16` | yes | RgbaF16 (and `RgbaF16Clamped`) |

| Pipeline | Colour type | Tag | Bytes/px |
|---|---|---|---|
| P0 | `Bgra8888` | null | 4 |
| P1 | `Rgba1010102` | gammaIsLinear=False, isSrgb=False, xyz=(0.6735,0.2790,-0.0019)(0.1657,0.6753,0.0300)(0.1251,0.0456,0.7972) | 4 |
| P2 | `RgbaF16` | gammaIsLinear=True, isSrgb=False, xyz=(0.6735,0.2790,-0.0019)(0.1657,0.6753,0.0300)(0.1251,0.0456,0.7972) | 8 |
| P3 | `RgbaF16` | null | 8 |

### 1.2 Raster surface, P0 — Bgra8888 / untagged

- `SKSurface.Create(SKImageInfo(8, 1, Bgra8888, Premul, <space>))` succeeded; the surface's own pixmap reports colour space null.
- Surface info colour type: `Bgra8888`.

| Painted `SKColor` | Stored sample | Decoded linear (x SDR white) | Back to 8-bit sRGB |
|---|---|---|---|
| red (255,0,0) | bgra 0 0 255 255 | (1.00000, 0.00000, 0.00000) | (255,0,0) |
| green (0,255,0) | bgra 0 255 0 255 | (0.00000, 1.00000, 0.00000) | (0,255,0) |
| blue (0,0,255) | bgra 255 0 0 255 | (0.00000, 0.00000, 1.00000) | (0,0,255) |
| white (255,255,255) | bgra 255 255 255 255 | (1.00000, 1.00000, 1.00000) | (255,255,255) |
| 50% grey (128,128,128) | bgra 128 128 128 255 | (0.21586, 0.21586, 0.21586) | (128,128,128) |
| 25% grey (64,64,64) | bgra 64 64 64 255 | (0.05127, 0.05127, 0.05127) | (64,64,64) |
| near black (1,1,1) | bgra 1 1 1 255 | (0.00030, 0.00030, 0.00030) | (1,1,1) |
| black (0,0,0) | bgra 0 0 0 255 | (0.00000, 0.00000, 0.00000) | (0,0,0) |

- **Verdict: an ordinary `SKColor` round-trips through this surface within 1/255 of sRGB.**

### 1.2 Raster surface, P1 — Rgba1010102 / PQ / Rec.2020

- `SKSurface.Create(SKImageInfo(8, 1, Rgba1010102, Premul, <space>))` succeeded; the surface's own pixmap reports colour space gammaIsLinear=False.
- Surface info colour type: `Rgba1010102`.

| Painted `SKColor` | Stored sample | Decoded linear (x SDR white) | Back to 8-bit sRGB |
|---|---|---|---|
| red (255,0,0) | word 0xCE053A20  r=544 g=334 b=224 a=3 | (0.99237, 0.00009, -0.00018) | (254,0,0) |
| green (0,255,0) | word 0xD62921DE  r=478 g=584 b=354 a=3 | (0.00016, 0.98977, -0.00048) | (1,254,0) |
| blue (0,0,255) | word 0xE4532527  r=295 g=201 b=581 a=3 | (-0.00036, 0.00011, 0.98798) | (0,0,254) |
| white (255,255,255) | word 0xE5194651  r=593 g=593 b=593 a=3 | (0.99027, 0.99027, 0.99027) | (254,254,254) |
| 50% grey (128,128,128) | word 0xDB56D5B5  r=437 g=437 b=437 a=3 | (0.21440, 0.21440, 0.21440) | (128,128,128) |
| 25% grey (64,64,64) | word 0xD354D535  r=309 g=309 b=309 a=3 | (0.05075, 0.05075, 0.05075) | (64,64,64) |
| near black (1,1,1) | word 0xC330CC33  r=51 g=51 b=51 a=3 | (0.00029, 0.00029, 0.00029) | (1,1,1) |
| black (0,0,0) | word 0xC0000000  r=0 g=0 b=0 a=3 | (0.00000, 0.00000, 0.00000) | (0,0,0) |

- **Verdict: an ordinary `SKColor` round-trips through this surface within 1/255 of sRGB.**

### 1.2 Raster surface, P2 — RgbaF16 / linear / Rec.2020

- `SKSurface.Create(SKImageInfo(8, 1, RgbaF16, Premul, <space>))` succeeded; the surface's own pixmap reports colour space gammaIsLinear=True.
- Surface info colour type: `RgbaF16`.

| Painted `SKColor` | Stored sample | Decoded linear (x SDR white) | Back to 8-bit sRGB |
|---|---|---|---|
| red (255,0,0) | halves r=0.627441 g=0.069031 b=0.016373 a=1.000000 | (1.00010, -0.00008, -0.00001) | (255,0,0) |
| green (0,255,0) | halves r=0.329346 g=0.919434 b=0.087952 a=1.000000 | (0.00017, 0.99987, -0.00006) | (1,255,0) |
| blue (0,0,255) | halves r=0.043274 g=0.011345 b=0.895020 a=1.000000 | (-0.00001, -0.00001, 0.99936) | (0,0,255) |
| white (255,255,255) | halves r=1.000000 g=0.999512 b=0.999512 a=1.000000 | (1.00032, 0.99945, 0.99950) | (255,255,255) |
| 50% grey (128,128,128) | halves r=0.215820 g=0.215698 b=0.215698 a=1.000000 | (0.21590, 0.21568, 0.21570) | (128,128,128) |
| 25% grey (64,64,64) | halves r=0.051239 g=0.051239 b=0.051239 a=1.000000 | (0.05124, 0.05124, 0.05124) | (64,64,64) |
| near black (1,1,1) | halves r=0.000304 g=0.000303 b=0.000303 a=1.000000 | (0.00030, 0.00030, 0.00030) | (1,1,1) |
| black (0,0,0) | halves r=0.000000 g=0.000000 b=0.000000 a=1.000000 | (0.00000, 0.00000, 0.00000) | (0,0,0) |

- **Verdict: an ordinary `SKColor` round-trips through this surface within 1/255 of sRGB.**

### 1.2 Raster surface, P3 — RgbaF16 / untagged

- `SKSurface.Create(SKImageInfo(8, 1, RgbaF16, Premul, <space>))` succeeded; the surface's own pixmap reports colour space null.
- Surface info colour type: `RgbaF16`.

| Painted `SKColor` | Stored sample | Decoded linear (x SDR white) | Back to 8-bit sRGB |
|---|---|---|---|
| red (255,0,0) | halves r=1.000000 g=0.000000 b=0.000000 a=1.000000 | (1.00000, 0.00000, 0.00000) | (255,0,0) |
| green (0,255,0) | halves r=0.000000 g=1.000000 b=0.000000 a=1.000000 | (0.00000, 1.00000, 0.00000) | (0,255,0) |
| blue (0,0,255) | halves r=0.000000 g=0.000000 b=1.000000 a=1.000000 | (0.00000, 0.00000, 1.00000) | (0,0,255) |
| white (255,255,255) | halves r=1.000000 g=1.000000 b=1.000000 a=1.000000 | (1.00000, 1.00000, 1.00000) | (255,255,255) |
| 50% grey (128,128,128) | halves r=0.501953 g=0.501953 b=0.501953 a=1.000000 | (0.21585, 0.21585, 0.21585) | (128,128,128) |
| 25% grey (64,64,64) | halves r=0.250977 g=0.250977 b=0.250977 a=1.000000 | (0.05127, 0.05127, 0.05127) | (64,64,64) |
| near black (1,1,1) | halves r=0.003922 g=0.003922 b=0.003922 a=1.000000 | (0.00030, 0.00030, 0.00030) | (1,1,1) |
| black (0,0,0) | halves r=0.000000 g=0.000000 b=0.000000 a=1.000000 | (0.00000, 0.00000, 0.00000) | (0,0,0) |

- **Verdict: an ordinary `SKColor` round-trips through this surface within 1/255 of sRGB.**

### 1.3 Direct3D 12 tier (measured)

- `D3D12.IsAvailable` = True; `IDXGIFactory1` = 0x1A594EC41D0 (hresult 0x00000000).
- `AllowSoftwareAdapter` = False.

| Adapter | Description | DXGI_ADAPTER_DESC1.Flags | Filtered as software? |
|---|---|---|---|
| 0 | Microsoft Basic Render Driver | 0x4 | True |
| 1 | Microsoft Basic Render Driver | 0x0 | True |
| 2 | Microsoft Basic Render Driver | 0x0 | True |

- Device: **Microsoft Basic Render Driver** (adapter 0x1A594EEED50, device 0x1A594FC5D10).
- **Measured on WARP.** This machine is a Hyper-V guest with no hardware display adapter (`Microsoft Hyper-V Video` only), so the hardware adapter list is empty and the only D3D12 device is the software rasteriser. Format support and Skia's acceptance of a tagged surface are device-independent questions; the timings in step 6 are not, and they say so.
- `GRContext.CreateDirect3D(device, queue, adapter)` succeeded.
- Skia's resource cache limit: 256 MiB.

#### P0 — Bgra8888 / untagged as D3D12 format 87 (`B8G8R8A8_UNORM`)

- Committed `B8G8R8A8_UNORM` texture 72x16 created (resource 0x1A594EE81E0).
- Skia accepted it as a **render target** with `Bgra8888` and a null colour space.

| Painted | Read back (raw) | Decoded linear (x SDR white) |
|---|---|---|
| red | bgra 0 0 255 255 | (1.00000, 0.00000, 0.00000) |
| green | bgra 0 255 0 255 | (0.00000, 1.00000, 0.00000) |
| blue | bgra 255 0 0 255 | (0.00000, 0.00000, 1.00000) |
| white | bgra 255 255 255 255 | (1.00000, 1.00000, 1.00000) |
| 50% grey | bgra 128 128 128 255 | (0.21586, 0.21586, 0.21586) |
| 25% grey | bgra 64 64 64 255 | (0.05127, 0.05127, 0.05127) |
| near black | bgra 1 1 1 255 | (0.00030, 0.00030, 0.00030) |
| black | bgra 0 0 0 255 | (0.00000, 0.00000, 0.00000) |
| 4x SDR white | bgra 255 255 255 255 | (1.00000, 1.00000, 1.00000) |

#### P1 — Rgba1010102 / PQ / Rec.2020 as D3D12 format 24 (`R10G10B10A2_UNORM`)

- Committed `R10G10B10A2_UNORM` texture 72x16 created (resource 0x1A598656700).
- Skia accepted it as a **render target** with `Rgba1010102` and the tagged colour space.

| Painted | Read back (raw) | Decoded linear (x SDR white) |
|---|---|---|
| red | word 0xCE153622  r=546 g=333 b=225 a=3 | (1.01285, -0.00233, -0.00004) |
| green | word 0xD61929DD  r=477 g=586 b=353 a=3 | (-0.01532, 1.00974, -0.00326) |
| blue | word 0xE4632529  r=297 g=201 b=582 a=3 | (0.00084, -0.00010, 0.99731) |
| white | word 0xE5294A52  r=594 g=594 b=594 a=3 | (0.99958, 0.99958, 0.99958) |
| 50% grey | word 0xDB56D5B5  r=437 g=437 b=437 a=3 | (0.21440, 0.21440, 0.21440) |
| 25% grey | word 0xD354D535  r=309 g=309 b=309 a=3 | (0.05075, 0.05075, 0.05075) |
| near black | word 0xC340D034  r=52 g=52 b=52 a=3 | (0.00031, 0.00031, 0.00031) |
| black | word 0xC0000000  r=0 g=0 b=0 a=3 | (0.00000, 0.00000, 0.00000) |
| 4x SDR white | word 0xEEABAAEA  r=746 g=746 b=746 a=3 | (4.00304, 4.00305, 4.00305) |

#### P2 — RgbaF16 / linear / Rec.2020 as D3D12 format 10 (`R16G16B16A16_FLOAT`)

- Committed `R16G16B16A16_FLOAT` texture 72x16 created (resource 0x1A5986564F0).
- Skia accepted it as a **render target** with `RgbaF16` and the tagged colour space.

| Painted | Read back (raw) | Decoded linear (x SDR white) |
|---|---|---|
| red | halves r=0.627441 g=0.069031 b=0.016373 a=1.000000 | (1.00010, -0.00008, -0.00001) |
| green | halves r=0.329346 g=0.919434 b=0.087952 a=1.000000 | (0.00017, 0.99987, -0.00006) |
| blue | halves r=0.043274 g=0.011345 b=0.895020 a=1.000000 | (-0.00001, -0.00001, 0.99936) |
| white | halves r=1.000000 g=0.999512 b=0.999512 a=1.000000 | (1.00032, 0.99945, 0.99950) |
| 50% grey | halves r=0.215820 g=0.215698 b=0.215698 a=1.000000 | (0.21590, 0.21568, 0.21570) |
| 25% grey | halves r=0.051239 g=0.051239 b=0.051239 a=1.000000 | (0.05124, 0.05124, 0.05124) |
| near black | halves r=0.000304 g=0.000303 b=0.000303 a=1.000000 | (0.00030, 0.00030, 0.00030) |
| black | halves r=0.000000 g=0.000000 b=0.000000 a=1.000000 | (0.00000, 0.00000, 0.00000) |
| 4x SDR white | halves r=3.998047 g=3.998047 b=3.998047 a=1.000000 | (3.99804, 3.99805, 3.99805) |

#### P3 — RgbaF16 / untagged as D3D12 format 10 (`R16G16B16A16_FLOAT`)

- Committed `R16G16B16A16_FLOAT` texture 72x16 created (resource 0x1A5986564F0).
- Skia accepted it as a **render target** with `RgbaF16` and a null colour space.

| Painted | Read back (raw) | Decoded linear (x SDR white) |
|---|---|---|
| red | halves r=1.000000 g=0.000000 b=0.000000 a=1.000000 | (1.00000, 0.00000, 0.00000) |
| green | halves r=0.000000 g=1.000000 b=0.000000 a=1.000000 | (0.00000, 1.00000, 0.00000) |
| blue | halves r=0.000000 g=0.000000 b=1.000000 a=1.000000 | (0.00000, 0.00000, 1.00000) |
| white | halves r=1.000000 g=1.000000 b=1.000000 a=1.000000 | (1.00000, 1.00000, 1.00000) |
| 50% grey | halves r=0.501953 g=0.501953 b=0.501953 a=1.000000 | (0.21585, 0.21585, 0.21585) |
| 25% grey | halves r=0.250977 g=0.250977 b=0.250977 a=1.000000 | (0.05127, 0.05127, 0.05127) |
| near black | halves r=0.003922 g=0.003922 b=0.003922 a=1.000000 | (0.00030, 0.00030, 0.00030) |
| black | halves r=0.000000 g=0.000000 b=0.000000 a=1.000000 | (0.00000, 0.00000, 0.00000) |
| 4x SDR white | halves r=1.824219 g=1.824219 b=1.824219 a=1.000000 | (3.99705, 3.99705, 3.99705) |

### 1.4 Writing a value above SDR white

Two mechanisms are swept: `SKPaint.ColorF` (a float colour, no colour space) and `SKShader.CreateColor(SKColorF, space)` with the surface's own colour space. Each row is one painted number and what the surface stored for it.

#### P0 — Bgra8888 / untagged

| Painted float | `ColorF` stored | `ColorF` linear (x white) | Shader stored | Shader linear (x white) |
|---|---|---|---|---|
| 0.25 | bgra 64 64 64 255 | 0.05127 | - | - |
| 0.50 | bgra 128 128 128 255 | 0.21586 | - | - |
| 0.75 | bgra 191 191 191 255 | 0.52100 | - | - |
| 1.00 | bgra 255 255 255 255 | 1.00000 | - | - |
| 1.50 | bgra 255 255 255 255 | 1.00000 | - | - |
| 2.00 | bgra 255 255 255 255 | 1.00000 | - | - |
| 4.00 | bgra 255 255 255 255 | 1.00000 | - | - |
| 10.00 | bgra 255 255 255 255 | 1.00000 | - | - |

#### P1 — Rgba1010102 / PQ / Rec.2020

| Painted float | `ColorF` stored | `ColorF` linear (x white) | Shader stored | Shader linear (x white) |
|---|---|---|---|---|
| 0.25 | word 0xD344D134  r=308 g=308 b=308 a=3 | 0.05013 | word 0xCFF3FCFF  r=255 g=255 b=255 a=3 | 0.02513 |
| 0.50 | word 0xDB46D1B4  r=436 g=436 b=436 a=3 | 0.21217 | word 0xDFF7FDFF  r=511 g=511 b=511 a=3 | 0.45219 |
| 0.75 | word 0xE0D8360D  r=525 g=525 b=525 a=3 | 0.51834 | word 0xEFFBFEFF  r=767 g=767 b=767 a=3 | 4.83337 |
| 1.00 | word 0xE5194651  r=593 g=593 b=593 a=3 | 0.99027 | word 0xFFFFFFFF  r=1023 g=1023 b=1023 a=3 | 49.26106 |
| 1.50 | word 0xEB7ADEB7  r=695 g=695 b=695 a=3 | 2.52755 | word 0xFFFFFFFF  r=1023 g=1023 b=1023 a=3 | 49.26106 |
| 2.00 | word 0xF01C0701  r=769 g=769 b=769 a=3 | 4.92085 | word 0xC0000000  r=0 g=0 b=0 a=3 | 0.00000 |
| 4.00 | word 0xFB7EDFB7  r=951 g=951 b=951 a=3 | 25.34734 | word 0xC0000000  r=0 g=0 b=0 a=3 | 0.00000 |
| 10.00 | word 0xFFFFFFFF  r=1023 g=1023 b=1023 a=3 | 49.26106 | word 0xC0000000  r=0 g=0 b=0 a=3 | 0.00000 |

#### P2 — RgbaF16 / linear / Rec.2020

| Painted float | `ColorF` stored | `ColorF` linear (x white) | Shader stored | Shader linear (x white) |
|---|---|---|---|---|
| 0.25 | halves r=0.050842 g=0.050842 b=0.050842 a=1.000000 | 0.05084 | halves r=0.249878 g=0.249878 b=0.249878 a=1.000000 | 0.24988 |
| 0.50 | halves r=0.213989 g=0.213867 b=0.213867 a=1.000000 | 0.21407 | halves r=0.500000 g=0.500000 b=0.500000 a=1.000000 | 0.50000 |
| 0.75 | halves r=0.522461 g=0.521973 b=0.521973 a=1.000000 | 0.52278 | halves r=0.749512 g=0.749512 b=0.749512 a=1.000000 | 0.74951 |
| 1.00 | halves r=1.000000 g=0.999512 b=0.999512 a=1.000000 | 1.00032 | halves r=1.000000 g=1.000000 b=1.000000 a=1.000000 | 1.00000 |
| 1.50 | halves r=2.537109 g=2.535156 b=2.535156 a=1.000000 | 2.53840 | halves r=1.499023 g=1.499023 b=1.499023 a=1.000000 | 1.49902 |
| 2.00 | halves r=4.953125 g=4.949219 b=4.949219 a=1.000000 | 4.95570 | halves r=2.000000 g=2.000000 b=2.000000 a=1.000000 | 2.00000 |
| 4.00 | halves r=25.312500 g=25.296875 b=25.296875 a=1.000000 | 25.32281 | halves r=3.998047 g=3.998047 b=3.998047 a=1.000000 | 3.99804 |
| 10.00 | halves r=223.750000 g=223.750000 b=223.625000 a=1.000000 | 223.75899 | halves r=10.000000 g=10.000000 b=10.000000 a=1.000000 | 9.99999 |

#### P3 — RgbaF16 / untagged

| Painted float | `ColorF` stored | `ColorF` linear (x white) | Shader stored | Shader linear (x white) |
|---|---|---|---|---|
| 0.25 | halves r=0.250000 g=0.250000 b=0.250000 a=1.000000 | 0.05088 | - | - |
| 0.50 | halves r=0.500000 g=0.500000 b=0.500000 a=1.000000 | 0.21404 | - | - |
| 0.75 | halves r=0.750000 g=0.750000 b=0.750000 a=1.000000 | 0.52252 | - | - |
| 1.00 | halves r=1.000000 g=1.000000 b=1.000000 a=1.000000 | 1.00000 | - | - |
| 1.50 | halves r=1.500000 g=1.500000 b=1.500000 a=1.000000 | 2.53716 | - | - |
| 2.00 | halves r=2.000000 g=2.000000 b=2.000000 a=1.000000 | 4.95385 | - | - |
| 4.00 | halves r=4.000000 g=4.000000 b=4.000000 a=1.000000 | 25.31466 | - | - |
| 10.00 | halves r=10.000000 g=10.000000 b=10.000000 a=1.000000 | 223.82628 | - | - |

### 1.5 Vulkan tier (measured)

- the loader offers 4 instance extension(s); `VK_KHR_surface` = **False**, `VK_KHR_win32_surface` = **False**.
**`vkCreateInstance` refused** with VkResult -9 (0xFFFFFFF7).

