# HDR working space spike — measured results

Run 2026-12-01 14:47:54 -05:00 on WIN11AIDEV, SkiaSharp 4.154.0.0, .NET 10.0.14.

## 4. Memory per window

Surfaces a D3D12 window holds, per `Win32D3D12Surface`: the flip-discard swap chain (3 buffers), the retained texture the frame is composed into (1), and one offscreen surface for a backdrop blur or a fade (1). Everything below is **arithmetic**: `width * height * bytesPerPixel` for each surface, summed.

### 1024x600

| Format | Bytes/px | Swap chain (3) | Retained | Offscreen | Total | Total MiB |
|---|---|---|---|---|---|---|
| P0 (Bgra8888) | 4 | 7,372,800 | 2,457,600 | 2,457,600 | 12,288,000 | 11.7 |
| P1 (Rgba1010102) | 4 | 7,372,800 | 2,457,600 | 2,457,600 | 12,288,000 | 11.7 |
| P2 (RgbaF16) | 8 | 14,745,600 | 4,915,200 | 4,915,200 | 24,576,000 | 23.4 |
| P3 (RgbaF16) | 8 | 14,745,600 | 4,915,200 | 4,915,200 | 24,576,000 | 23.4 |

P2 and P3 hold twice P0's bytes: **24,576,000 vs 12,288,000** at this size, a difference of 11.7 MiB for the window.

### 1920x1080

| Format | Bytes/px | Swap chain (3) | Retained | Offscreen | Total | Total MiB |
|---|---|---|---|---|---|---|
| P0 (Bgra8888) | 4 | 24,883,200 | 8,294,400 | 8,294,400 | 41,472,000 | 39.6 |
| P1 (Rgba1010102) | 4 | 24,883,200 | 8,294,400 | 8,294,400 | 41,472,000 | 39.6 |
| P2 (RgbaF16) | 8 | 49,766,400 | 16,588,800 | 16,588,800 | 82,944,000 | 79.1 |
| P3 (RgbaF16) | 8 | 49,766,400 | 16,588,800 | 16,588,800 | 82,944,000 | 79.1 |

P2 and P3 hold twice P0's bytes: **82,944,000 vs 41,472,000** at this size, a difference of 39.6 MiB for the window.

### 3840x2160

| Format | Bytes/px | Swap chain (3) | Retained | Offscreen | Total | Total MiB |
|---|---|---|---|---|---|---|
| P0 (Bgra8888) | 4 | 99,532,800 | 33,177,600 | 33,177,600 | 165,888,000 | 158.2 |
| P1 (Rgba1010102) | 4 | 99,532,800 | 33,177,600 | 33,177,600 | 165,888,000 | 158.2 |
| P2 (RgbaF16) | 8 | 199,065,600 | 66,355,200 | 66,355,200 | 331,776,000 | 316.4 |
| P3 (RgbaF16) | 8 | 199,065,600 | 66,355,200 | 66,355,200 | 331,776,000 | 316.4 |

P2 and P3 hold twice P0's bytes: **331,776,000 vs 165,888,000** at this size, a difference of 158.2 MiB for the window.

### Measured against estimated

- `QueryVideoMemoryInfo` before any surface: **0 bytes** in use (budget 16,373,983,232 bytes).
- after creating 20 textures (four formats' worth of a 1920x1080 window): **249,692,160 bytes**, a change of 249,692,160 bytes.
- arithmetic for those 20 surfaces: 248,832,000 bytes.

## 6. Performance

**This is fill-rate measurement, not a general benchmark.** Two scenes: **fill-heavy** is 40 large translucent rectangles over each other, the worst case for bandwidth because every pixel is read and written repeatedly; **page** is a recorded demo page drawn once as an image, which is what a real frame mostly is. Two warm-up frames then 24 measured frames per cell, synchronous submit between frames, at 1920x1080 and 3840x2160.

The adapter is identified below so these numbers cannot be mistaken for another machine's. A hardware adapter is always tried before WARP.

- device: **Microsoft Basic Render Driver — software (WARP), LUID 0x0000000200005816, DXGI_ADAPTER_FLAG 0x4, key 1414-8c-0**.
- **This is WARP, not a GPU.** The machine had no hardware adapter, so every pixel below was rasterised on the CPU. Format support is still measured correctly; the *times* are not a GPU measurement and only the ratios between formats are worth reading.

| Scene | Size | Format | Draw ms/frame | Submit ms/frame | Total ms/frame | Frames/s | vs P0 |
|---|---|---|---|---|---|---|---|
| fill-heavy | 1920x1080 | P0 | 0.24 | 4.43 | 4.67 | 214.2 | 1.00x |
| fill-heavy | 1920x1080 | P1 | 0.14 | 6.38 | 6.52 | 153.4 | 1.40x |
| fill-heavy | 1920x1080 | P2 | 0.20 | 12.91 | 13.10 | 76.3 | 2.81x |
| fill-heavy | 1920x1080 | P3 | 0.18 | 12.43 | 12.61 | 79.3 | 2.70x |
| page | 1920x1080 | P0 | 0.09 | 2.29 | 2.38 | 420.1 | 1.00x |
| page | 1920x1080 | P1 | 0.17 | 12.43 | 12.60 | 79.3 | 5.30x |
| page | 1920x1080 | P2 | 0.16 | 8.99 | 9.15 | 109.3 | 3.84x |
| page | 1920x1080 | P3 | 0.16 | 2.94 | 3.10 | 322.9 | 1.30x |
| fill-heavy | 3840x2160 | P0 | 0.19 | 17.11 | 17.31 | 57.8 | 1.00x |
| fill-heavy | 3840x2160 | P1 | 0.20 | 18.93 | 19.12 | 52.3 | 1.10x |
| fill-heavy | 3840x2160 | P2 | 0.21 | 51.86 | 52.07 | 19.2 | 3.01x |
| fill-heavy | 3840x2160 | P3 | 0.20 | 49.66 | 49.86 | 20.1 | 2.88x |
| page | 3840x2160 | P0 | 0.15 | 7.15 | 7.29 | 137.2 | 1.00x |
| page | 3840x2160 | P1 | 0.17 | 46.56 | 46.73 | 21.4 | 6.41x |
| page | 3840x2160 | P2 | 0.16 | 32.77 | 32.93 | 30.4 | 4.52x |
| page | 3840x2160 | P3 | 0.17 | 9.95 | 10.11 | 98.9 | 1.39x |

Draw is recording and flushing the frame; submit is waiting for the device to finish it, which on WARP is where the rasterisation happens. The `vs P0` column is total time divided by P0's total time for the same scene and size.

