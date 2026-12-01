# Running the HDR probe on hardware

Two commands. The first takes the GPU number this machine could not take; the second puts the picture on
the real panel. Both of the questions it was built to ask have now been answered by you — the A/B
gradient verdict and whether the extended region bands — and this page records what came back, what is by
construction rather than a defect, and how to re-run it if anything needs a second look.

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
   adapter **LUID**, the raw `DXGI_ADAPTER_FLAG`, and Kolvir's own vendor-device key. (One caveat, newly
   found: `DxgiAdapterDesc1` in the interop declares the structure four bytes too long, so that line's
   **LUID high half and flag can be wrong** — section 9.3. `-- present` prints the correctly-read LUID and
   flag beside it, so if the two disagree, the present output is the one to believe.);
2. the memory table (arithmetic per surface, plus a `QueryVideoMemoryInfo` measurement);
3. the timings — **fill-heavy** (40 large layered translucent rectangles, the worst case for bandwidth)
   and **page** (a recorded demo page drawn once) at **1920×1080** and **3840×2160**, for P0–P3 — plus,
   under each P0 row, P0's submit median and the p95/median spread so you can see how much of a ratio is
   noise.

**What to send back:** `spike-out/RESULTS-perf.md`, the whole file.

Roughly two to four minutes: 2 scenes × 2 sizes × 4 formats × 202 frames.

---

## 2. The picture

```
dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- present
```

A 1200×1000 window opens. It starts in **SDR**; press **H** to switch to HDR and **H** again to go back;
**Esc** or the close button quits.

### What changed since your last run

Three things, all of them because of what your run showed:

- **The gradient is a real ramp again.** It was 48 discrete multiples, which you correctly objected to —
  it made "does it even have an SDR half anymore?" unanswerable. It is now **one bar, linear in light,
  from 0 at the left edge to 10× SDR white at the right**, a different value in every one of its 1152
  columns, crossing white one tenth of the way across. The stepped bar is still there underneath it,
  labelled, so you can see what a deliberate step looks like next to whatever the pipeline does. The
  vertical mark on the smooth bar is the harness rail (6.00×), above which the scene clamps on purpose.
- **There are now four taste bars: A, B, C and D.** Same black→white gradient, four constructions. **A** is an
  ordinary `SKColor` gradient in the linear working surface, so it interpolates in *light* — what P2 gives
  you for free. **B** interpolates in sRGB values first, which is what Kolvir does today. **C** is the
  obvious fix — SkiaSharp's colour-space argument, passed sRGB — and it measures **identical to A**, so it
  does not work. **D** is the fix that does work: stops pre-interpolated in sRGB, so the shader lands on B.
  Midpoints are printed: A **0.5015**, B **0.2156**, C **0.5015**, D **0.2157**.
- **The display read was fixed.** Last run it could not find your panel at all (`EnumOutputs` returned
  nothing) and then printed `DXGI_COLOR_SPACE_TYPE -1` while claiming to watch a colour space. Both are
  fixed; section 2 below is what you will see instead.

### What is in the window

- **The clipping ladder, built twice.** Seventeen values, 1.00× to 5.00× SDR white in 0.25× steps.
  - **Small-area row:** each value as a 64×64 patch, where a QD-OLED approaches its *small-window* peak.
  - **Large-area row:** the same values as 120-px-tall bars, where the *sustained* ceiling shows.
  - **Under every bar is the same bar under a 50% black scrim**, carrying half the light.
  - You have already reported this: **both rows merged at 4.00×**, so the panel's effective ceiling for
    those areas is ≈2.0× SDR white ≈406 nits. It stays in the scene so a different Windows HDR setting or
    a second display can be compared — **nothing about it needs reporting again** unless it has moved.
- **The smooth ramp and the stepped reference bar** (above).
- **Bars A and B** (above).
- A field of 1×–8× blobs, an 8× highlight and its scrimmed twin, and a backdrop blur over the left half.
- An **ordinary SDR strip** along the bottom: a search text box, a list of small labels, three buttons and
  a label, drawn through Kolvir's normal page painting. That strip is criterion 2 — and on your last run
  it passed.

### What it prints

- **A table of every adapter and every output on it** — description, LUID, `VendorId:DeviceId`, and for
  each adapter every output with its device name, size, position and whether it is attached. The window's
  own monitor (`\\.\DISPLAY1` and so on) is named first, and the harness says **which rule** it used to
  pick the output. If your panel still cannot be found, this table is why it could not be, in one glance.
- **The display's numbers, each with its source**: `IDXGIOutput6::GetDesc1` (`MaxLuminance`,
  `MaxFullFrameLuminance`, `MinLuminance`, `ColorSpace`, `BitsPerColor`, all four chromaticities), then
  the **EDID** the monitor advertises — read straight from the registry, no DXGI involved — with
  `desired_content_max_luminance`, `desired_content_max_frame_avg_luminance`, `min_luminance` and the
  EOTFs it offers. Then Windows' **SDR white level** if reachable. Anything that could not be read says
  so and says what it used instead.
- **The tone-map rail** it chose, and where the number came from: 1.15× the larger reported peak, never
  below 6.00×.
- **`CheckColorSpaceSupport`** for colour space 0, **10 (scRGB)** and 12 before anything is attempted —
  three rows, so whether the chain can present scRGB is a reading rather than an assumption.
- On every `H`: the `HRESULT` of `ResizeBuffers`, `SetColorSpace1` and `SetHDRMetaData`, then a
  **four-second watch of the output's colour space** — a real `DXGI_COLOR_SPACE_TYPE` with its name on
  every sample, or the `HRESULT` of the failing call. If the output cannot be identified at all, it says
  that it is **not** watching instead of printing a placeholder.
- A table of what the working surface holds at seventeen sample points **before** the present conversion,
  including both A/B midpoints, the ramp at 1×/2×/10×, every ladder value and its twin.
- A PNG per state in `spike-out/present/`: `toggle-01-hdr.png`, `toggle-02-sdr.png`, … — the encode for
  that state, decoded back through a Reinhard map so it can be viewed on an SDR screen. (PNG cannot carry
  HDR, so these are what the pipeline produced, not what your panel shows.)

If a call fails, the harness prints the method and the `HRESULT` and **stays in SDR**. `SetColorSpace1`
returning `0x887A0004` (`DXGI_ERROR_UNSUPPORTED`) means this display mode cannot present PQ: switch
Windows HDR on and press `H` again.

### The questions — both now answered

Press `H` to switch modes and look at the two places the last run was about. Both came back:

**1. The smooth ramp above white — answered: no visible banding.** You reported the smooth ramp as
smooth, with the banding confined to the "DISCRETE" bar beside it. Two things that are **by
construction** and not defects, recorded here so a later reader does not mistake them:

- the **"DISCRETE" bar** is a stepped reference — 48 discrete multiples, drawn so there is a visible
  example of what a step looks like;
- the **smooth ramp looks like bar A** ("the darker part is all in the first 20 %") **because it is
  defined as a ramp linear in light**. Half the light arrives at half its length, so the perceptual
  mid-grey lands at 10 % of the bar. It is the bar that tests *banding* — a long smooth ramp crossing
  white a tenth of the way across — and it is **not** the gradient-interpolation test. That test is
  A vs B vs D below, and its verdict is in §9.4 of `RESULTS.md`.

**2. Bars A–D — answered: B, and D reproduces B.** You read B as the smooth one with a 50 % grey middle,
and A as reaching mid-grey in its first 10–20 %. That is exactly the predicted 21.6 %, and it is the
finding the recommendation is built on. The window shows **four** bars because the obvious fix turned out
not to work:

| Bar | What it is | Midpoint |
|---|---|---|
| A | `SKColor` gradient in the linear surface — interpolates in light | 0.5015 |
| B | sRGB interpolation, per pixel — what today's pipeline does | 0.2156 |
| C | the same, via `CreateLinearGradient`'s colour-space argument (sRGB) | **0.5015** — unchanged; the argument does not do it |
| D | sRGB interpolation by pre-interpolated stops, drawn as a shader | **0.2157** — matches B |

Glance at C and D if you like: **D should look like B** (that is the fix), **C should look like A** (that
is the fix that does not work). Nothing else is needed.

If you want to report more, these are still useful:

1. Whether the **adapter/output table** found your G8, and which LUID and output it named.
2. Whether the **two ladder rows still merge at 4.00×**, and whether they still merge in the same place.

### Screenshots, and what to send back

Press `H`, **wait for the settle watch to finish**, then:

- **`Win+Shift+S`** → drag a rectangle round the window → paste into Paint → save as
  **`kolvir-hdr-on.png`**.
- Press `H` back to SDR, wait for its settle watch, snip the same rectangle → **`kolvir-hdr-off.png`**.

A crop of just bar A and bar B, in both modes, would be ideal if it is easy.

Send:

1. the answer to the A/B question — one sentence is enough;
2. both PNGs;
3. `spike-out/RESULTS-present.md` — the full console transcript, written when the window closes;
4. anything that looks wrong, especially anything about the ramp or the adapter table.

---

## 3. The second monitor, and the dark ring you saw

Thanks — the phone photo and "around the actual border of the underlying dot that was blurred" narrowed it a
long way. A dark ring pinned to the *source* shape's edge, with the core and the far field correct, is an
overshoot: either a filter with a negative lobe, or alpha handled the wrong way round. Both would be ours,
so this build measures it directly instead of guessing.

Run the same command and drag the window between the two monitors. New things in the window and console:

- **`B` turns the backdrop blur off and on.** Press it while looking at the blob row.
  - **Ring survives with the blur off** → the ring is added *after* our pixels: the compositor or the
    panel. Nothing we change in the working space will remove it.
  - **Ring vanishes with the blur off** → it is in the blur path, and the table below says whose edge it is.
- **A capture PNG every time the window moves or you press `H`**:
  `spike-out/present/capture-<n>-<monitor>-<size>-<rung>.png`. That is our pixels after the present
  conversion, at that monitor and size. **If the capture is clean and the panel is not, the artefact is
  downstream of us.** If you drag between the monitors without changing the window size, the two captures
  should be byte-identical — that is worth knowing.
- **A capability table for the monitor the window is now on**, printed on every move: all three colour
  spaces' `CheckColorSpaceSupport` flags, the rung in use, the chain format, the colour space we set and
  the colour space the output reports. If the chain is in PQ and that monitor says PQ is not presentable,
  it now **drops a rung** and says which one and why, rather than staying there.
- **Both monitors' numbers side by side**, including each display's `MaxLuminance`,
  `MaxFullFrameLuminance`, friendly name and EDID figures — so the two panels can be compared in one
  screen of transcript.
- **A blur-halo table and figure**, `spike-out/present/blur-diagnostic.png`, with the stored F16 values
  across a bright disc's edge in six configurations. On this machine it reads clean in all of them
  (monotonic through the edge, no dip, premultiplied and unpremultiplied identical), which is why the
  question is now "is the capture clean?" rather than "which filter is wrong?".

### The three things to try

1. **Press `B`** on the second monitor with the window over the blob row. Does the dark ring survive with
   the blur off? One word answers it.
2. **Outside the harness**, on that monitor: set **sharpness to 0 / a neutral picture mode** and see if the
   ring goes. Also worth a glance: whether the monitor is in an HDR mode when the window is dragged onto it
  (Windows keeps per-display HDR state, and the console's table will say which colour space it reports).
3. **Send the capture PNG** from that monitor — `capture-*.png` in `spike-out/present/`, the one whose name
   contains the second monitor's name.

And if you want to do the ladder on that panel too, the reading is the same as before: where the bars stop
differing from their 50 % scrimmed twins, and where a bar stops differing from the one beside it. If it
merges somewhere **other than 4.00×**, then ≈2.0× headroom is a property of the G8 rather than of Windows'
mapping, which is the last open question in the report.

If you want to describe the ring more precisely, these are the shapes worth distinguishing — you have
already named one, so this is only if it changes: **banding or posterised steps** in the blur, **blocky
tiles**, **a dark ring or halo** at the source edge (what you described), **colour fringing**, or **flicker
as it settles**.

---

## 4. What a pass looks like

Taken from section 10 of `RESULTS.md`, in the order that matters:

1. **Bar A looks acceptable or bar B looks right** — that is the question the recommendation is waiting on.
2. **The SDR strip is unchanged** between HDR and SDR — same text weight, same colours, same white level.
   **Already passed on your panel.** This is criterion 2.
3. **A scrimmed twin is dimmer than its bar but not black**, below the merging points. If a twin goes
   nearly black while its bar is bright, the working surface is blending in PQ rather than linear.
4. **No banding** on the smooth ramp below white, and none that is objectionable above it; the stepped
   bar beside it should still be visibly stepped.
5. **The blur still looks like a blur** of bright content. **Already passed.**
6. **No colour shift in flat UI** between HDR and SDR — mid-greys included. **Already passed.**

---

## 5. Smoke test, and forcing the failure path

`KOLVIR_SPIKE_PRESENT_SELFTEST=1 dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- present`
presents SDR, attempts HDR, returns to SDR and exits without waiting for a key — everything the
interactive run prints, plus the per-state PNGs, so `spike-out/RESULTS-present.md` is still worth sending
if the window itself is the problem.

`KOLVIR_SPIKE_PRESENT_FORCE_HDR_FAILURE=1` (with the self-test) makes the harness treat a successful
`SetColorSpace1` as `DXGI_ERROR_UNSUPPORTED`, so the "stay in SDR and say why" path can be seen. It prints
`[forced]` while doing it and never reports a failure it did not have. You do not need this; it exists
because the machine the harness was built on accepts the PQ colour space on a display that cannot show it.
