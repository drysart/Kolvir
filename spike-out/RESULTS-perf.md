# HDR working space spike — measured results

Run 2026-12-01 12:31:22 -05:00 on WIN11AIDEV, SkiaSharp 4.154.0.0, .NET 10.0.14.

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

**This is fill-rate measurement, not a general benchmark**, and on this machine it is not even a GPU measurement: there is no display adapter, so the D3D12 device is WARP and every pixel is rasterised on the CPU. What it measures is Skia's per-pixel cost of blending and converting into each format. A hardware GPU would move these numbers by an order of magnitude; the *ratio* between formats is the part worth reading.

Two scenes: **fill-heavy** is 40 large translucent rectangles over each other, which is the worst case for bandwidth because every pixel is read and written repeatedly; **page** is a recorded demo page drawn once as an image, which is what a real frame mostly is.

- device: **Microsoft Basic Render Driver** (WARP).

| Scene | Size | Format | Draw ms/frame | Submit ms/frame | Total ms/frame | Frames/s | vs P0 |
|---|---|---|---|---|---|---|---|
| fill-heavy | 1920x1080 | P0 | 0.14 | 4.18 | 4.32 | 231.5 | 1.00x |
| fill-heavy | 1920x1080 | P1 | 0.26 | 5.05 | 5.31 | 188.3 | 1.23x |
| fill-heavy | 1920x1080 | P2 | 0.23 | 13.17 | 13.40 | 74.6 | 3.10x |
| fill-heavy | 1920x1080 | P3 | 0.22 | 13.31 | 13.53 | 73.9 | 3.13x |
| page | 1920x1080 | P0 | 0.10 | 2.36 | 2.46 | 406.8 | 1.00x |
| page | 1920x1080 | P1 | 0.17 | 11.83 | 12.00 | 83.4 | 4.88x |
| page | 1920x1080 | P2 | 0.17 | 8.41 | 8.58 | 116.6 | 3.49x |
| page | 1920x1080 | P3 | 0.11 | 2.80 | 2.90 | 344.3 | 1.18x |
| fill-heavy | 3840x2160 | P0 | 0.20 | 15.41 | 15.61 | 64.1 | 1.00x |
| fill-heavy | 3840x2160 | P1 | 0.24 | 19.15 | 19.39 | 51.6 | 1.24x |
| fill-heavy | 3840x2160 | P2 | 0.21 | 50.72 | 50.92 | 19.6 | 3.26x |
| fill-heavy | 3840x2160 | P3 | 0.20 | 51.95 | 52.16 | 19.2 | 3.34x |
| page | 3840x2160 | P0 | 0.18 | 7.72 | 7.90 | 126.6 | 1.00x |
| page | 3840x2160 | P1 | 0.18 | 48.02 | 48.20 | 20.7 | 6.10x |
| page | 3840x2160 | P2 | 0.17 | 33.33 | 33.50 | 29.9 | 4.24x |
| page | 3840x2160 | P3 | 0.21 | 10.58 | 10.79 | 92.7 | 1.37x |

Draw is recording and flushing the frame; submit is waiting for the device to finish it, which on WARP is where the rasterisation happens. The `vs P0` column is total time divided by P0's total time for the same scene and size.

