# HDR working space spike — measured results

Run 2026-12-01 12:23:24 -05:00 on WIN11AIDEV, SkiaSharp 4.154.0.0, .NET 10.0.14.

## 3. HDR headroom

### 3.1 Raw values at sampled points

Linear luminance as a multiple of SDR white, decoded from each pipeline's own samples by the conversion in section 2.1. 1.00 means "as bright as white"; anything above it is headroom the display would have to reproduce.

| Sample | P0 | P1 | P2 | P3 |
|---|---|---|---|---|
| 1x white bar | 1.000 | 0.990 | 1.000 | 1.000 |
| 2x white bar | 1.000 | 1.996 | 1.999 | 1.998 |
| 4x white bar | 1.000 | 3.967 | 3.998 | 3.997 |
| 10x white bar | 1.000 | 9.900 | 9.994 | 9.987 |
| gradient, quarter way | 0.235 | 0.191 | 0.335 | 0.234 |
| gradient, half way | 1.000 | 0.990 | 1.000 | 1.000 |
| gradient, far end | 1.000 | 9.900 | 9.994 | 9.987 |
| highlight (8x) | 1.000 | 6.787 | 6.831 | 6.824 |
| highlight + 50% scrim | 0.212 | 0.145 | 3.402 | 1.353 |
| 4x bar | 1.000 | 3.967 | 3.998 | 3.997 |
| 4x bar + 50% scrim | 0.212 | 0.105 | 1.990 | 0.804 |
| backdrop blur over highlight | 0.188 | 0.187 | 0.188 | 0.188 |

**The raw sample as stored**, for the bar that matters most:

| Sample | P0 | P1 | P2 | P3 |
|---|---|---|---|---|
| 4x white bar | `bgra 255 255 255 255` | `word 0xEE9BA6E9  r=745 g=745 b=745 a=3` | `halves r=3.998047 g=3.998047 b=3.998047 a=1.000000` | `halves r=1.824219 g=1.824219 b=1.824219 a=1.000000` |
| 10x white bar | `bgra 255 255 255 255` | `word 0xF4FD3F4F  r=847 g=847 b=847 a=3` | `halves r=10.000000 g=9.992188 b=9.992188 a=1.000000` | `halves r=2.697266 g=2.697266 b=2.697266 a=1.000000` |

### 3.2 Tone-mapped pictures

Tone map operator: **Reinhard**, `L / (1 + L)` applied to linear light per channel, then sRGB-encoded and rounded. It is the same operator for every pipeline, so the four pictures differ only where the stored light differs. The `scene-clamped-*.png` beside each one is the same scene with a plain clamp, which is what an SDR display does.

| File | What it is |
|---|---|
| `hdr/scene-reinhard-P0.png` | P0 through Reinhard |
| `hdr/scene-clamped-P0.png` | P0 clamped at 1.0 |
| `hdr/scene-reinhard-P1.png` | P1 through Reinhard |
| `hdr/scene-clamped-P1.png` | P1 clamped at 1.0 |
| `hdr/scene-reinhard-P2.png` | P2 through Reinhard |
| `hdr/scene-clamped-P2.png` | P2 clamped at 1.0 |
| `hdr/scene-reinhard-P3.png` | P3 through Reinhard |
| `hdr/scene-clamped-P3.png` | P3 clamped at 1.0 |

### 3.3 What a 50% black scrim leaves of a highlight

This is the case that separates an encoded working space from a linear one. A 50% black scrim is drawn with an ordinary `SKColor(0,0,0,128)`; the compositor mixes it with whatever is underneath **in the destination's storage encoding**. In a linear space that is half the light. In an encoded space it is half the *code*, and decoding half a code is much darker than half the light.

| Pipeline | 4x bar | 4x bar under a 50% scrim | Fraction of the bar left | Highlight (8x) | Highlight under scrim | Fraction left |
|---|---|---|---|---|---|---|
| P0 | 1.000 | 0.212 | 0.212 | 1.000 | 0.212 | 0.212 |
| P1 | 3.967 | 0.105 | 0.027 | 6.787 | 0.145 | 0.021 |
| P2 | 3.998 | 1.990 | 0.498 | 6.831 | 3.402 | 0.498 |
| P3 | 3.997 | 0.804 | 0.201 | 6.824 | 1.353 | 0.198 |

Arithmetic for the same question, so the measurement can be checked against theory:

| Blending done in | 4x bar under a 50% scrim |
|---|---|
| linear light | 2.000 |
| sRGB-encoded values | 0.812 |
| PQ-encoded values | 0.107 |

