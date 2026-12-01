# HDR working space spike — measured results

Run 2026-12-01 12:24:15 -05:00 on WIN11AIDEV, SkiaSharp 4.154.0.0, .NET 10.0.14.

## 2.5 The crops, for looking at

One sheet per subject: one row per pipeline, the same pixels cropped from the same page index in every pipeline and magnified with nearest-neighbour sampling. The `-diff.png` sheet beside it shows each pipeline's distance from P0 amplified 16x about mid grey — that is the one where a one-code rounding difference and a blending difference look different.

| Sheet | Difference sheet | Page | Region | What it shows |
|---|---|---|---|---|
| `crops/text-menu-paragraph.png` | `crops/text-menu-paragraph-diff.png` | `menus` | 248,340 542x60 at 2x | small paragraph under the View menu button |
| `crops/text-word-8x.png` | `crops/text-word-8x-diff.png` | `menus` | 250,344 122x14 at 8x | five words of that paragraph, magnified 8x |
| `crops/text-menu-rows.png` | `crops/text-menu-rows-diff.png` | `menus` | 248,148 452x152 at 2x | the View menu, open |
| `crops/text-list-labels.png` | `crops/text-list-labels-diff.png` | `menus` | 16,155 184x145 at 2x | navigation list rows |
| `crops/text-list-label-8x.png` | `crops/text-list-label-8x-diff.png` | `menus` | 24,194 152x16 at 8x | one navigation row, magnified 8x |
| `crops/text-list-view-table.png` | `crops/text-list-view-table-diff.png` | `list-views` | 380,150 520x150 at 2x | list view rows and headers |
| `crops/shape-rounded-corner.png` | `crops/shape-rounded-corner-diff.png` | `menus` | 884,12 76x64 at 6x | rounded corner of a filled button |
| `crops/shape-scrim.png` | `crops/shape-scrim-diff.png` | `busy-indicator-and-overlay` | 300,200 600x360 at 2x | translucent overlay scrim |

