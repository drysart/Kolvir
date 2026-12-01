# HDR working space spike — measured results

Run 2026-12-01 16:38:06 -05:00 on WIN11AIDEV, SkiaSharp 4.154.0.0, .NET 10.0.14.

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

| Scene | Size | Format | Draw median ms | Total median ms | Total p95 ms | Frames/s | vs P0 |
|---|---|---|---|---|---|---|---|
| fill-heavy | 1920x1080 | P0 | 0.139 | 4.301 | 5.047 | 233 | 1.00x |

(fill-heavy 1920x1080: submit median 4.162 ms, p95/median 1.17.)

| fill-heavy | 1920x1080 | P1 | 0.123 | 4.757 | 5.505 | 210 | 1.11x |
| fill-heavy | 1920x1080 | P2 | 0.179 | 13.002 | 14.453 | 77 | 3.02x |
| fill-heavy | 1920x1080 | P3 | 0.182 | 12.982 | 13.977 | 77 | 3.02x |
| page | 1920x1080 | P0 | 0.106 | 2.279 | 2.761 | 439 | 1.00x |

(page 1920x1080: submit median 2.172 ms, p95/median 1.21.)

| page | 1920x1080 | P1 | 0.172 | 12.254 | 15.324 | 82 | 5.38x |
| page | 1920x1080 | P2 | 0.163 | 8.652 | 10.099 | 116 | 3.80x |
| page | 1920x1080 | P3 | 0.117 | 2.923 | 3.383 | 342 | 1.28x |
| fill-heavy | 3840x2160 | P0 | 0.189 | 15.526 | 17.731 | 64 | 1.00x |

(fill-heavy 3840x2160: submit median 15.337 ms, p95/median 1.14.)

| fill-heavy | 3840x2160 | P1 | 0.195 | 18.801 | 21.395 | 53 | 1.21x |
| fill-heavy | 3840x2160 | P2 | 0.189 | 49.719 | 54.979 | 20 | 3.20x |
| fill-heavy | 3840x2160 | P3 | 0.187 | 49.897 | 56.416 | 20 | 3.21x |
| page | 3840x2160 | P0 | 0.174 | 7.604 | 8.240 | 132 | 1.00x |

(page 3840x2160: submit median 7.429 ms, p95/median 1.08.)

| page | 3840x2160 | P1 | 0.165 | 47.597 | 51.636 | 21 | 6.26x |
| page | 3840x2160 | P2 | 0.180 | 36.564 | 39.067 | 27 | 4.81x |
| page | 3840x2160 | P3 | 0.164 | 10.409 | 11.315 | 96 | 1.37x |

Draw is recording and flushing the frame; total is draw plus waiting for the device to finish it. `200` frames per cell after 2 warm-up frames, synchronous submit between frames. The median is what `vs P0` is computed from, and the p95 is there so a reader can see how much of the difference is spread rather than shift: when the median is a fraction of a millisecond, a ratio inside a few tens of percent is not a result. The submit median for P0 in each cell is printed under the table.

