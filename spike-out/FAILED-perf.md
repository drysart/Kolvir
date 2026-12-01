# HDR working space spike — measured results

Run 2026-12-01 12:30:55 -05:00 on WIN11AIDEV, SkiaSharp 4.154.0.0, .NET 10.0.14.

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
| fill-heavy | 1920x1080 | P0 | 0.19 | 5.10 | 5.30 | 188.8 | 1.00x |
| fill-heavy | 1920x1080 | P1 | 0.19 | 4.90 | 5.09 | 196.4 | 0.96x |
| fill-heavy | 1920x1080 | P2 | 0.33 | 14.14 | 14.47 | 69.1 | 2.73x |
| fill-heavy | 1920x1080 | P3 | 0.24 | 14.89 | 15.12 | 66.1 | 2.86x |
| page | 1920x1080 | P0 | 0.12 | 2.05 | 2.17 | 461.6 | 1.00x |
| page | 1920x1080 | P1 | 0.19 | 13.76 | 13.96 | 71.7 | 6.44x |
| page | 1920x1080 | P2 | 0.22 | 9.11 | 9.33 | 107.2 | 4.31x |
| page | 1920x1080 | P3 | 0.19 | 3.09 | 3.28 | 304.7 | 1.51x |

## Run aborted

```
System.IndexOutOfRangeException: Index was outside the bounds of the array.
   at Kolvir.Spike.Hdr.PerfAndMemory.Performance(StringBuilder log) in C:\Users\trf\.copilot\repos\copilot-worktrees\Kolvir\reimagined-goggles\spike\Kolvir.Spike.Hdr\PerfAndMemory.cs:line 195
   at Kolvir.Spike.Hdr.PerfAndMemory.Run(StringBuilder log, Boolean includePerf) in C:\Users\trf\.copilot\repos\copilot-worktrees\Kolvir\reimagined-goggles\spike\Kolvir.Spike.Hdr\PerfAndMemory.cs:line 48
   at Kolvir.Spike.Hdr.Program.Main(String[] args) in C:\Users\trf\.copilot\repos\copilot-worktrees\Kolvir\reimagined-goggles\spike\Kolvir.Spike.Hdr\Program.cs:line 58
```
