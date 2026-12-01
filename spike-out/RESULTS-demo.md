# HDR working space spike — measured results

Run 2026-12-01 12:21:42 -05:00 on WIN11AIDEV, SkiaSharp 4.154.0.0, .NET 10.0.14.

## 2. SDR fidelity: what an existing page looks like in each working space

All 76 demo pages rendered at 1200x800 through one control tree per pipeline, from the same assembly. Every render is converted to 8-bit sRGB by the conversion in section 2.1 before anything is compared, so a difference in the table is a difference a reader could see on an SDR display.

### 2.1 The conversion used on every pipeline

| Pipeline | Conversion to 8-bit sRGB |
|---|---|
| P0 | as-is: 8-bit BGRA, no conversion. |
| P1 | code/1023 -> PQ EOTF -> linear on the 10000-nit scale, divided by 203 nits (SDR white) -> Rec.2020 to sRGB matrix -> sRGB OETF, clamp, round. |
| P2 | half -> linear Rec.2020 -> Rec.2020 to sRGB matrix -> sRGB OETF, clamp, round. |
| P3 | half -> sRGB EOTF (untagged F16 stores the encoded value a control wrote) -> sRGB OETF, clamp, round. |

**Dithering: none.** Every sample is clamped to 0..1, scaled to 255 and rounded half away from zero, with no ordered dither and no error diffusion. Dither would move counts in the table below by a few percent per page in both directions and make two pipelines look closer than they are, so none is applied and the rounding rule is stated instead.

### 2.2 Per-page difference against P0

Columns: **differing** is the number of pixels with at least one channel more than 1/255 away from P0, **max** is the largest single-channel difference in 8-bit steps, **mean** is the mean absolute difference over all three channels of every pixel. The `P0 twice` column is the same pipeline rendered twice: it is the noise floor, and any page whose pipeline numbers sit at that level was not changed by the pipeline at all.

| # | Page | P0 twice differing | P0 twice max | P0 twice mean | P1 differing | P1 max | P1 mean | P2 differing | P2 max | P2 mean | P3 differing | P3 max | P3 mean |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 0 | split-container | 0 | 0 | 0.0000 | 956631 | 35 | 1.2594 | 20440 | 45 | 0.1872 | 8729 | 2 | 0.0041 |
| 1 | stack-panel | 0 | 0 | 0.0000 | 957053 | 35 | 1.2255 | 20994 | 29 | 0.1769 | 8245 | 2 | 0.0040 |
| 2 | text-input | 0 | 0 | 0.0000 | 957517 | 35 | 1.1948 | 16232 | 29 | 0.1601 | 6996 | 2 | 0.0031 |
| 3 | dialogs | 0 | 0 | 0.0000 | 957363 | 35 | 1.1961 | 15297 | 29 | 0.1618 | 6832 | 2 | 0.0032 |
| 4 | table-layout | 0 | 0 | 0.0000 | 957702 | 35 | 1.2258 | 22026 | 29 | 0.1609 | 6221 | 2 | 0.0028 |
| 5 | labels-and-text | 0 | 0 | 0.0000 | 957647 | 35 | 1.1937 | 16565 | 29 | 0.1547 | 6072 | 2 | 0.0028 |
| 6 | buttons-and-input | 0 | 0 | 0.0000 | 957448 | 35 | 1.1853 | 16511 | 43 | 0.1606 | 6943 | 2 | 0.0033 |
| 7 | check-boxes-and-radios | 0 | 0 | 0.0000 | 956936 | 35 | 1.2392 | 19298 | 45 | 0.1803 | 8617 | 2 | 0.0039 |
| 8 | progress-bars | 0 | 0 | 0.0000 | 957493 | 35 | 1.1968 | 18418 | 40 | 0.1735 | 7226 | 2 | 0.0034 |
| 9 | group-boxes | 0 | 0 | 0.0000 | 956531 | 35 | 1.2779 | 24434 | 44 | 0.2450 | 10936 | 2 | 0.0055 |
| 10 | borders | 0 | 0 | 0.0000 | 957001 | 35 | 1.2597 | 24462 | 40 | 0.1875 | 12846 | 2 | 0.0058 |
| 11 | filters | 0 | 0 | 0.0000 | 954938 | 35 | 1.4597 | 109582 | 48 | 0.9728 | 31738 | 2 | 0.0140 |
| 12 | rich-text | 0 | 0 | 0.0000 | 956639 | 35 | 1.2490 | 18264 | 53 | 0.1947 | 9147 | 2 | 0.0042 |
| 13 | images-and-layout | 0 | 0 | 0.0000 | 957641 | 35 | 3.7796 | 462377 | 43 | 6.5763 | 244036 | 2 | 0.1011 |
| 14 | relative-sizing | 0 | 0 | 0.0000 | 957209 | 35 | 1.1473 | 22488 | 59 | 0.2032 | 8697 | 2 | 0.0042 |
| 15 | selection-and-clipboard | 0 | 0 | 0.0000 | 957389 | 35 | 1.2004 | 16324 | 29 | 0.1579 | 6709 | 2 | 0.0031 |
| 16 | scrolling | 0 | 0 | 0.0000 | 957533 | 35 | 1.2692 | 25700 | 29 | 0.2642 | 7146 | 2 | 0.0033 |
| 17 | lists | 0 | 0 | 0.0000 | 957396 | 35 | 1.3625 | 38572 | 29 | 0.4958 | 6675 | 2 | 0.0031 |
| 18 | performance-list-box | 0 | 0 | 0.0000 | 957437 | 35 | 1.1546 | 10710 | 22 | 0.0879 | 6841 | 2 | 0.0032 |
| 19 | performance-controls | 0 | 0 | 0.0000 | 957437 | 35 | 1.1552 | 10816 | 22 | 0.0880 | 6862 | 2 | 0.0032 |
| 20 | combo-boxes | 0 | 0 | 0.0000 | 957535 | 35 | 1.1705 | 14665 | 22 | 0.0949 | 6801 | 2 | 0.0031 |
| 21 | tab-controls | 0 | 0 | 0.0000 | 957100 | 35 | 1.1905 | 14173 | 44 | 0.0998 | 7152 | 2 | 0.0032 |
| 22 | tool-tips | 0 | 0 | 0.0000 | 957377 | 35 | 1.1571 | 12184 | 43 | 0.0917 | 6731 | 2 | 0.0031 |
| 23 | list-views | 0 | 0 | 0.0000 | 955499 | 35 | 1.6446 | 66530 | 29 | 0.8668 | 11526 | 2 | 0.0052 |
| 24 | tree-view | 0 | 0 | 0.0000 | 956899 | 35 | 1.3759 | 37845 | 46 | 0.4777 | 8078 | 2 | 0.0038 |
| 25 | numeric-up-down | 0 | 0 | 0.0000 | 956488 | 35 | 1.2459 | 17038 | 22 | 0.1223 | 8873 | 2 | 0.0039 |
| 26 | track-bars | 0 | 0 | 0.0000 | 957626 | 35 | 1.1945 | 16432 | 45 | 0.0962 | 6218 | 2 | 0.0028 |
| 27 | link-labels | 0 | 0 | 0.0000 | 956958 | 35 | 1.2481 | 18764 | 44 | 0.1415 | 8797 | 2 | 0.0040 |
| 28 | status-and-tool-strips | 0 | 0 | 0.0000 | 956832 | 35 | 1.2500 | 20056 | 38 | 0.1188 | 8342 | 2 | 0.0038 |
| 29 | menus | 0 | 0 | 0.0000 | 957472 | 35 | 1.2164 | 18588 | 22 | 0.0991 | 6438 | 2 | 0.0030 |
| 30 | date-and-time | 0 | 0 | 0.0000 | 956411 | 35 | 1.2741 | 19895 | 22 | 0.1404 | 9887 | 2 | 0.0043 |
| 31 | text-box-autocomplete | 0 | 0 | 0.0000 | 956739 | 35 | 1.2365 | 18617 | 22 | 0.1227 | 8803 | 2 | 0.0039 |
| 32 | multi-line-text | 0 | 0 | 0.0000 | 954070 | 35 | 1.4733 | 31632 | 22 | 0.2677 | 14610 | 2 | 0.0062 |
| 33 | text-box-spans | 0 | 0 | 0.0000 | 954459 | 35 | 1.4815 | 31822 | 45 | 0.2683 | 15627 | 2 | 0.0073 |
| 34 | undo-and-redo | 0 | 0 | 0.0000 | 954159 | 35 | 1.4887 | 34340 | 54 | 0.2266 | 15115 | 2 | 0.0067 |
| 35 | fonts-from-a-file | 0 | 0 | 0.0000 | 954989 | 35 | 1.7962 | 43232 | 22 | 0.3643 | 30040 | 2 | 0.0131 |
| 36 | inherited-appearance | 0 | 0 | 0.0000 | 957007 | 35 | 1.3637 | 43540 | 22 | 0.1854 | 17130 | 2 | 0.0086 |
| 37 | tab-order | 0 | 0 | 0.0000 | 956960 | 35 | 1.3807 | 38791 | 43 | 0.1567 | 9285 | 2 | 0.0041 |
| 38 | animations | 0 | 0 | 0.0000 | 957164 | 35 | 1.1930 | 14743 | 35 | 0.1005 | 7337 | 2 | 0.0034 |
| 39 | colour-picker | 0 | 0 | 0.0000 | 920654 | 86 | 1.2370 | 25423 | 74 | 0.2791 | 9261 | 2 | 0.0041 |
| 40 | font-dialog | 0 | 0 | 0.0000 | 955871 | 35 | 1.3077 | 23471 | 22 | 0.1511 | 11358 | 2 | 0.0057 |
| 41 | colour-dialog | 0 | 0 | 0.0000 | 957519 | 35 | 1.1813 | 19362 | 43 | 0.1061 | 7176 | 2 | 0.0034 |
| 42 | split-buttons | 0 | 0 | 0.0000 | 957472 | 35 | 1.1957 | 16092 | 43 | 0.0979 | 6772 | 2 | 0.0031 |
| 43 | expander | 0 | 0 | 0.0000 | 956918 | 35 | 1.2858 | 30989 | 53 | 0.1308 | 8295 | 2 | 0.0037 |
| 44 | wrap-panel | 0 | 0 | 0.0000 | 956775 | 35 | 1.2309 | 19793 | 40 | 0.1229 | 9321 | 2 | 0.0046 |
| 45 | busy-indicator-and-overlay | 0 | 0 | 0.0000 | 957155 | 35 | 1.2435 | 51319 | 40 | 0.1530 | 39014 | 2 | 0.0147 |
| 46 | toast | 0 | 0 | 0.0000 | 957030 | 35 | 1.2264 | 17736 | 39 | 0.1094 | 7536 | 2 | 0.0035 |
| 47 | toast-animation | 0 | 0 | 0.0000 | 957061 | 35 | 1.2636 | 21888 | 43 | 0.1188 | 7728 | 2 | 0.0035 |
| 48 | overlay-fade | 0 | 0 | 0.0000 | 957420 | 35 | 1.2294 | 49706 | 40 | 0.1396 | 37742 | 2 | 0.0140 |
| 49 | svg-icons | 0 | 0 | 0.0000 | 957589 | 35 | 1.1914 | 21577 | 74 | 0.1781 | 9375 | 2 | 0.0042 |
| 50 | svg-recolour | 0 | 0 | 0.0000 | 956791 | 35 | 1.2046 | 16921 | 73 | 0.1301 | 7115 | 2 | 0.0033 |
| 51 | svg-and-a-raster-twin | 0 | 0 | 0.0000 | 957412 | 35 | 1.2043 | 22482 | 60 | 0.1607 | 8126 | 2 | 0.0035 |
| 52 | animated-gif | 56 | 14 | 0.0003 | 957568 | 76 | 1.1632 | 15045 | 182 | 0.0973 | 6463 | 208 | 0.0237 |
| 53 | gif-frames | 0 | 0 | 0.0000 | 957450 | 35 | 1.1489 | 12712 | 73 | 0.0937 | 6623 | 2 | 0.0030 |
| 54 | gif-out-of-view | 0 | 0 | 0.0000 | 957576 | 35 | 1.2053 | 19302 | 73 | 0.1070 | 6764 | 2 | 0.0030 |
| 55 | animated-webp | 133 | 200 | 0.0090 | 957550 | 192 | 1.1793 | 16346 | 95 | 0.0979 | 6388 | 187 | 0.0071 |
| 56 | webp-frames | 0 | 0 | 0.0000 | 957435 | 35 | 1.1499 | 12787 | 73 | 0.0947 | 6699 | 2 | 0.0030 |
| 57 | measured-rendering | 0 | 0 | 0.0000 | 957434 | 35 | 1.2156 | 18070 | 35 | 0.1010 | 6654 | 2 | 0.0031 |
| 58 | zoom | 0 | 0 | 0.0000 | 956761 | 35 | 1.1736 | 15006 | 45 | 0.0986 | 7154 | 2 | 0.0032 |
| 59 | drag-drop-lifetime | 0 | 0 | 0.0000 | 956266 | 35 | 1.3512 | 28580 | 44 | 0.1498 | 9677 | 2 | 0.0043 |
| 60 | chromeless-window | 0 | 0 | 0.0000 | 957043 | 35 | 1.2620 | 22599 | 22 | 0.1164 | 7665 | 2 | 0.0037 |
| 61 | app-badge | 0 | 0 | 0.0000 | 957147 | 35 | 1.2316 | 19201 | 22 | 0.1078 | 7482 | 2 | 0.0036 |
| 62 | audio | 0 | 0 | 0.0000 | 957128 | 35 | 1.2379 | 20726 | 22 | 0.1151 | 8036 | 2 | 0.0038 |
| 63 | virtual-dom | 0 | 0 | 0.0000 | 957168 | 35 | 1.2007 | 17045 | 43 | 0.1082 | 8012 | 2 | 0.0037 |
| 64 | observables | 0 | 0 | 0.0000 | 956921 | 35 | 1.2159 | 15852 | 22 | 0.1087 | 7973 | 2 | 0.0038 |
| 65 | observable-list | 0 | 0 | 0.0000 | 955918 | 35 | 1.3109 | 22371 | 22 | 0.1494 | 10749 | 2 | 0.0051 |
| 66 | observable-set | 0 | 0 | 0.0000 | 955999 | 35 | 1.3299 | 25465 | 22 | 0.1503 | 10318 | 2 | 0.0049 |
| 67 | observable-dictionary | 0 | 0 | 0.0000 | 955961 | 35 | 1.2974 | 21420 | 22 | 0.1423 | 10287 | 2 | 0.0048 |
| 68 | effective-in-view | 0 | 0 | 0.0000 | 957328 | 35 | 1.2086 | 17349 | 22 | 0.1095 | 7724 | 2 | 0.0036 |
| 69 | graphics-acceleration | 0 | 0 | 0.0000 | 957036 | 35 | 1.4258 | 45156 | 29 | 0.4762 | 7578 | 2 | 0.0036 |
| 70 | popups | 0 | 0 | 0.0000 | 953361 | 35 | 1.4447 | 32759 | 44 | 0.2207 | 17274 | 2 | 0.0091 |
| 71 | rich-label-markup | 0 | 0 | 0.0000 | 954581 | 35 | 1.4037 | 27599 | 53 | 0.1866 | 12299 | 2 | 0.0053 |
| 72 | asset-loading | 0 | 0 | 0.0000 | 956835 | 35 | 1.3465 | 34660 | 22 | 0.1538 | 12159 | 2 | 0.0056 |
| 73 | baseline-align | 0 | 0 | 0.0000 | 955995 | 35 | 1.2912 | 32255 | 44 | 0.1435 | 17366 | 2 | 0.0086 |
| 74 | backdrop-filter | 0 | 0 | 0.0000 | 953765 | 35 | 1.4009 | 67886 | 45 | 0.7729 | 58298 | 7 | 0.0773 |
| 75 | gauge | 0 | 0 | 0.0000 | 918870 | 69 | 1.1917 | 21194 | 72 | 0.1319 | 8250 | 2 | 0.0040 |

### 2.3 Headline

| Pipeline | Pages identical to P0 | Worst page (differing pixels) | Worst max delta | Mean delta over all pages |
|---|---|---|---|---|
| P0 twice | 74 of 76 | animated-webp (133 of 960000) | 200 | 0.0001 |
| P1 | 0 of 76 | table-layout (957702 of 960000) | 192 | 1.3026 |
| P2 | 0 of 76 | images-and-layout (462377 of 960000) | 182 | 0.2755 |
| P3 | 0 of 76 | images-and-layout (244036 of 960000) | 208 | 0.0072 |

**P0 twice worst five pages**

- `animated-webp` — 133 differing pixels, max 200, mean 0.0090
- `animated-gif` — 56 differing pixels, max 14, mean 0.0003
- `split-container` — 0 differing pixels, max 0, mean 0.0000
- `stack-panel` — 0 differing pixels, max 0, mean 0.0000
- `text-input` — 0 differing pixels, max 0, mean 0.0000

**P1 worst five pages**

- `table-layout` — 957702 differing pixels, max 35, mean 1.2258
- `labels-and-text` — 957647 differing pixels, max 35, mean 1.1937
- `images-and-layout` — 957641 differing pixels, max 35, mean 3.7796
- `track-bars` — 957626 differing pixels, max 35, mean 1.1945
- `svg-icons` — 957589 differing pixels, max 35, mean 1.1914

**P2 worst five pages**

- `images-and-layout` — 462377 differing pixels, max 43, mean 6.5763
- `filters` — 109582 differing pixels, max 48, mean 0.9728
- `backdrop-filter` — 67886 differing pixels, max 45, mean 0.7729
- `list-views` — 66530 differing pixels, max 29, mean 0.8668
- `busy-indicator-and-overlay` — 51319 differing pixels, max 40, mean 0.1530

**P3 worst five pages**

- `images-and-layout` — 244036 differing pixels, max 2, mean 0.1011
- `backdrop-filter` — 58298 differing pixels, max 7, mean 0.0773
- `busy-indicator-and-overlay` — 39014 differing pixels, max 2, mean 0.0147
- `overlay-fade` — 37742 differing pixels, max 2, mean 0.0140
- `filters` — 31738 differing pixels, max 2, mean 0.0140

### 2.4 Round trip of every sRGB level, level by level

All 256 levels of an ordinary sRGB grey pushed through each pipeline's encoding and back through the documented conversion. Arithmetic, not a render: it says whether a pipeline loses precision uniformly or only somewhere.

| Pipeline | Levels exact | Levels within 1 | Max error (codes) | Levels off by more than 1 | Worst level |
|---|---|---|---|---|---|
| P0 | 256 of 256 | 256 of 256 | 0 | 0 | - |
| P1 | 256 of 256 | 256 of 256 | 0 | 0 | - |
| P2 | 256 of 256 | 256 of 256 | 0 | 0 | - |
| P3 | 256 of 256 | 256 of 256 | 0 | 0 | - |

| Pipeline | 0-25 | 26-51 | 52-76 | 77-102 | 103-127 | 128-153 | 154-178 | 179-204 | 205-229 | 230-255 |
|---|---|---|---|---|---|---|---|---|---|---|
| P0 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 |
| P1 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 |
| P2 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 |
| P3 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 | 0.00 |

Mean absolute error in codes per band. P0 is the reference and is exact by construction.

Every PNG is in `spike-out/sdr/<pipeline>/<index>-<page id>.png`.

