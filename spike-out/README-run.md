# Running the HDR probe on hardware

Two commands. The first takes the GPU number this machine could not take; the second puts the picture on
the real panel and gives you **four numbers** to report instead of a set of impressions.

Requirements: a checkout of this branch and the **.NET 10 SDK**. Nothing else — SkiaSharp's native library
already contains the 10-bit and half-float paths, so there is no new native dependency. (Section 6 of
`RESULTS.md` is the byte-level proof of that claim.)

```
git fetch origin spike/hdr-working-space
git checkout spike/hdr-working-space
```

The branch is disposable: it is a spike, it will be deleted afterwards, and every file in it is under
`spike/` or `spike-out/`. Nothing touches `src/`.

---

## 1. The GPU number

```
dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- perf
```

**Do not** set `KOLVIR_D3D12_ALLOW_SOFTWARE`. The harness always tries hardware first and only falls back
to WARP if there is none, so an unset variable is the right state.

**What changed in this build:** 200 measured frames per cell (was 24) after 2 warm-up frames, and the
table now reports **median** and **p95** instead of a mean, because on a real GPU the totals are a
fraction of a millisecond and a 24-frame mean is inside the noise. `vs P0` is computed from the medians.

**It prints, in order:**

1. one line naming the adapter — description, whether it is **hardware** or **software (WARP)**, the
   adapter **LUID**, the raw `DXGI_ADAPTER_FLAG`, and Kolvir's own vendor-device key;
2. the memory table (arithmetic per surface, plus a `QueryVideoMemoryInfo` measurement);
3. the timings — **fill-heavy** (40 large layered translucent rectangles, the worst case for bandwidth)
   and **page** (a recorded demo page drawn once) at **1920×1080** and **3840×2160**, for P0–P3 — plus,
   under each P0 row, P0's submit median and the p95/median spread so you can see how much of a ratio is
   noise.

**What to send back:** `spike-out/RESULTS-perf.md`, the whole file.

Roughly two to four minutes: 2 scenes × 2 sizes × 4 formats × 202 frames.

---

## 2. The picture, and the four numbers

```
dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- present
```

A 1200×1000 window opens. It starts in **SDR**; press **H** to switch to HDR and **H** again to go back;
**Esc** or the close button quits.

### What is in the window

- **The clipping ladder, built twice.** Seventeen values, 1.00× to 5.00× SDR white in 0.25× steps.
  - **Small-area row:** each value as a 64×64 patch. This is where a QD-OLED approaches its *small-window*
    peak, the number it advertises.
  - **Large-area row:** the same seventeen values as 120-px-tall bars across the window, so most of the
    window is lit. This is where the *sustained* ceiling shows, and on your panel it should be well below
    the advertised peak.
  - **Under every bar is the same bar under a 50% black scrim**, which carries half the light.
- A 48-step gradient from 1× to 10× — stepped by construction, not banding.
- A field of 1×–8× blobs, an 8× highlight and its scrimmed twin, and a backdrop blur over the left half.
- An **ordinary SDR strip** along the bottom: a search text box, a list of small labels, three buttons and
  a label, cut from the `Buttons and input` demo page and drawn through Kolvir's normal page painting. That
  strip is criterion 2 — ordinary `SKColor` controls must look unchanged next to HDR content.

### What it prints

- **What the display reports**, from `IDXGIOutput6::GetDesc1`: `MaxLuminance` (small patch),
  `MaxFullFrameLuminance`, `MinLuminance`, `ColorSpace`, `BitsPerColor`, all four chromaticities, and
  Windows' **SDR white level** from `DisplayConfigGetDeviceInfo`. It also prints both peaks as multiples
  of SDR white and the ratio between them — **that gap is your panel's average-brightness story**.
- **The tone-map rail** it chose: 1.15× the larger of the two reported peaks, never below 6.00×. It is
  printed with the numbers it came from, and it sits *above* the ladder's top so the ladder measures the
  display rather than the harness.
- **`CheckColorSpaceSupport`** for colour space 0 and colour space 12 before anything is attempted.
- On every `H`: the `HRESULT` of `ResizeBuffers`, `SetColorSpace1` and `SetHDRMetaData` (with the exact
  HDR10 values written), then a **four-second watch of the output's colour space** — each change printed
  with a timestamp and the window repainted. Entering HDR is a two-stage affair (DXGI, then the
  compositor and panel); **only the settled state counts**, and the watch is what tells you it settled.
- A table of what the working surface holds at fourteen sample points **before** the present conversion,
  including every ladder value and its twin: the proof that nothing clamped on our side.
- A PNG per state in `spike-out/present/`: `toggle-01-hdr.png`, `toggle-02-sdr.png`, … — the encode for
  that state, decoded back through a Reinhard map so it can be viewed on an SDR screen. (PNG cannot carry
  HDR, so these are what the pipeline produced, not what your panel shows.)

If a call fails, the harness prints the method and the `HRESULT` and **stays in SDR**. `SetColorSpace1`
returning `0x887A0004` (`DXGI_ERROR_UNSUPPORTED`) means this display mode cannot present PQ: switch
Windows HDR on and press `H` again.

### The four numbers to report

Wait until the console says the settle watch has finished, then read the two rows:

1. **Small-area row, (a):** the multiple where a patch stops being distinguishable from the one above it
   in value. That multiple × 203 is **the small-window peak**.
2. **Small-area row, (b):** the multiple where a patch stops being distinguishable from its own scrimmed
   twin directly below it. That should be about **half** the number in (1); if it is not, say so.
3. **Large-area row, (a):** the same reading for the big bars — the **sustained ceiling**.
4. **Large-area row, (b):** the same scrim comparison for the big bars.

Then one sentence that is worth more than everything else:

> **Do the two rows merge at the same place?**

- **If the small row merges later** than the large row, average-brightness limiting and tone mapping are
  both present and now quantified — the gap between them is the story, and it should be roughly the ratio
  of the two peaks the harness printed.
- **If they merge at the same place**, the display behaves like a flat clip and the interpretation is
  simpler.

A note on what to expect, so a surprise is legible: your display is a **QD-OLED G8**, whose 1000 nits is a
small-window figure, and **Windows HDR Calibration has been run on it**, so Windows may already be
tone-mapping HDR content into the calibrated range before the panel sees it. A sustained ceiling well
under 1000 nits on the large row, and a knee rather than a hard edge, is the expected answer — not a
fault. The ladder is the ground truth precisely because it does not need to know what the calibration app
or the OSD did.

### Screenshots, and what to send back

Press `H`, **wait for the settle watch to finish**, then:

- **`Win+Shift+S`** → drag a rectangle round the window → paste into Paint → save as
  **`kolvir-hdr-on.png`**.
- Press `H` back to SDR, wait for its settle watch, snip the same rectangle → **`kolvir-hdr-off.png`**.

Send:

1. both PNGs;
2. `spike-out/RESULTS-present.md` — the full console transcript, written when the window closes;
3. the **four numbers** and the one sentence about whether the rows merge together;
4. anything that changed with Windows HDR switched off versus on (check 2), and whether the SDR strip
   looked identical in both states.

---

## 3. What a pass looks like

Taken from section 10 of `RESULTS.md`, in the order that matters:

1. **The four ladder numbers exist** — you can read a merging point in each row. That is the measurement
   the offscreen work could not make.
2. **The SDR strip is unchanged** between HDR and SDR — same text weight, same colours, same white level.
   This is the check most likely to fail, and it is criterion 2.
3. **A scrimmed twin is dimmer than its bar but not black**, below the merging points. If a twin goes
   nearly black while its bar is bright, the working surface is blending in PQ rather than linear.
4. **No banding** beyond the deliberate step edges, and no colour cast in the dark half of the gradient.
5. **The blur still looks like a blur** of bright content.
6. **No colour shift in flat UI** between HDR and SDR.

---

## 4. Smoke test, and forcing the failure path

`KOLVIR_SPIKE_PRESENT_SELFTEST=1 dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- present`
presents SDR, attempts HDR, returns to SDR and exits without waiting for a key — everything the
interactive run prints, plus the per-state PNGs, so `spike-out/RESULTS-present.md` is still worth sending
if the window itself is the problem.

`KOLVIR_SPIKE_PRESENT_FORCE_HDR_FAILURE=1` (with the self-test) makes the harness treat a successful
`SetColorSpace1` as `DXGI_ERROR_UNSUPPORTED`, so the "stay in SDR and say why" path can be seen. It prints
`[forced]` while doing it and never reports a failure it did not have. You do not need this; it exists
because the machine the harness was built on accepts the PQ colour space on a display that cannot show it.
