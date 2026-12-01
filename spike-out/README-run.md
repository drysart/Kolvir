# Running the HDR probe on hardware

Two commands. The first takes the GPU number this machine could not take; the second puts the HDR
picture on a real panel and gives you a pass/fail list you can apply by eye.

Requirements: a checkout of this branch and the **.NET 10 SDK**. Nothing else — SkiaSharp's native
library already contains the 10-bit and half-float paths, so there is nothing to install and no new
native dependency. (Section 6 of `RESULTS.md` is the byte-level proof of that claim.)

```
git fetch origin spike/hdr-working-space
git checkout spike/hdr-working-space
```

The branch is disposable: it is a spike, it will be deleted after this, and it contains nothing that
belongs in `develop` — every file is under `spike/`, plus the `spike-out/` artefacts.

---

## 1. The GPU number

```
dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- perf
```

**Do not** set `KOLVIR_D3D12_ALLOW_SOFTWARE`. The harness always tries hardware first and only falls
back to WARP if there is none, so an unset variable is the right state.

**It prints, in order:**

1. one line naming the adapter — description, whether it is **hardware** or **software (WARP)**, the
   adapter **LUID**, the raw `DXGI_ADAPTER_FLAG` value, and Kolvir's own vendor-device key. That line is
   what stops these numbers being mistaken for another machine's.
2. the memory table (arithmetic per surface, plus a `QueryVideoMemoryInfo` measurement).
3. the timings: two scenes — **fill-heavy** (40 large layered translucent rectangles, the worst case for
   bandwidth) and **page** (a recorded demo page drawn once) — at **1920×1080** and **3840×2160**, for
   P0, P1, P2 and P3, with a `vs P0` ratio per row.

**Frame counts are identical to the WARP table in the report:** 2 warm-up frames then 24 measured
frames per cell, synchronous submit between frames. That is deliberate, so your ratios and the WARP
ratios can be read against each other.

**What to send back:** `spike-out/RESULTS-perf.md` — the whole file, which contains the adapter line and
every table. If you only paste one thing, paste the adapter line and the `vs P0` column.

---

## 2. The HDR picture

```
dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- present
```

A 1200×1000 window opens with its **name in the title bar** so it is obvious which one to photograph. It
starts in **SDR**. Press **H** to switch to HDR and **H** again to switch back; **Esc** or the close
button quits.

**What is in the window.** The top 800 rows are the HDR scene: bars at 1×, 2×, 4× and 10× SDR white; a
gradient that runs 0→10× in sixteen measured steps; an 8× highlight and the same highlight under a 50%
black scrim; a 4× bar and the same bar scrimmed; and a backdrop blur over a field of 1×–8× blobs. The
bottom 200 rows are an **ordinary SDR strip** cut from the `Buttons and input` demo page — a search text
box, a list of small labels, three buttons and a label — drawn through Kolvir's normal page and control
painting. That strip is what checks criterion 2 (ordinary `SKColor` controls keep working) on a real
panel.

**What it prints** (all of it is worth keeping):

- the device line, hardware or WARP, with the LUID;
- the flip-model swap chain creation, `CreateSwapChainForHwnd`, with its `HRESULT`;
- **`IDXGISwapChain3::CheckColorSpaceSupport`** for colour space 0 (`RGB_FULL_G22_NONE_P709`) and colour
  space 12 (`RGB_FULL_G2084_NONE_P2020`), with the raw flag bits and whether *present* and *overlay* are
  supported. This is the data point that says whether the panel and the OS will take a PQ chain at all.
- on each `H`: `ResizeBuffers` to the new format, `SetColorSpace1`, and `SetHDRMetaData` with the exact
  HDR10 values written (Rec.2020 primaries, D65, max/min mastering luminance, MaxCLL, MaxFALL) — each
  with its `HRESULT`.
- a table of what the working surface holds **before** the present conversion, at ten sample points, in
  multiples of SDR white. This is the proof that the surface carries 1×, 2×, 4× and 10× rather than
  clamping: the numbers come from the image that is drawn, not from a claim about it.

**If HDR cannot be entered**, the console says which call refused and with what `HRESULT`, and the window
**stays in SDR**. `SetColorSpace1` returning `0x887A0004` (`DXGI_ERROR_UNSUPPORTED`) means this display
mode cannot present PQ — switch Windows HDR on for that monitor and press `H` again. Nothing crashes and
nothing pretends.

**The conversion, stated once.** The scene is drawn into one `RgbaF16` surface tagged **linear /
Rec.2020** and clamped at **4.926× SDR white** (1000 nits ÷ 203 nits — the identity tone map, no curve of
ours). That single image is presented through both chains, so exactly one conversion happens at present:
Skia converts **linear Rec.2020 → PQ/Rec.2020** for the 10-bit HDR chain, and **linear Rec.2020 → sRGB**
(with the Rec.2020→sRGB primaries matrix) for the 8-bit SDR chain. Reference white is **203 nits** — the
BT.2408 HDR10 value, and the one step 1.2 measured Skia using (an sRGB white lands at PQ code 593 =
203 cd/m²). So 1× = 203 nits, 10× = 2030 nits, and the numbers are absolute. The **peak luminance
assumed** is 1000 nits and it is an assumption, not a reading from the panel: it only decides where the
clamp sits, and the harness says so out loud at start-up.

### What a pass looks like

Take both screenshots first, then check. **Preconditions:** Windows HDR switched **on** for that display
(Settings → Display → HDR), windowed (not exclusive fullscreen), and leave the "SDR content brightness"
slider where Windows put it.

1. **The bars are distinguishable above white.** 1× and 2× clearly different, 2×/4× different,
   4×/10× different. If 1× and 2× look identical, the chain is not in an HDR colour space.
2. **The SDR strip is unchanged.** Between the HDR screenshot and the SDR screenshot, the label, button,
   text box and list rows must look the same — same weight, same colour, same white level. This is the
   check most likely to fail, and the one that decides criterion 2.
3. **The scrim behaves.** Over the 4× bar, a 50% black scrim should leave the bar **about half as
   bright** — still clearly brighter than the surrounding grey. If it goes nearly black, the working
   surface is blending in PQ rather than linear.
4. **Nothing bands.** The gradient should be smooth. Look for steps in the dark half and for a colour
   cast there; a PQ surface can band, a 10-bit linear one should not.
5. **The blur still looks like a blur** of bright content — not a flat wash, not a clipped rectangle.
6. **No colour shift in flat UI.** Compare a mid-grey panel or a border between the two screenshots. A
   shift means primaries or white point are being applied twice.

### Screenshots, and what to send back

Press `H`, wait for the console to say `HDR mode active`, then:

- **`Win+Shift+S`** → drag a rectangle round the window → the snip lands on the clipboard → paste into
  Paint and save as **`kolvir-hdr-on.png`**.
- Press `H` back to SDR, wait for `SetColorSpace1(RGB_FULL_G22_NONE_P709)` in the console, snip the same
  rectangle and save as **`kolvir-hdr-off.png`**.

Send:

1. both PNGs;
2. `spike-out/RESULTS-present.md` — the console transcript, written when the window closes;
3. the display model and its claimed peak brightness, if you know them;
4. for check 3, the one word: "about half", "dimmer", or "nearly black".

That is everything the recommendation is missing. Sections 1–8 of `RESULTS.md` are the offscreen
measurements; this run supplies the two things no VM here can: a GPU timing, and a panel.

---

## 3. Smoke test, if the window will not open

`KOLVIR_SPIKE_PRESENT_SELFTEST=1 dotnet run --project spike/Kolvir.Spike.Hdr -c Release -- present`
presents SDR, attempts HDR, returns to SDR and exits without waiting for a key. It prints everything the
interactive run prints, so `spike-out/RESULTS-present.md` is still worth sending if the window itself is
the problem. It also writes `spike-out/present/present-scene-sdr.png` and
`spike-out/present/present-scene-hdr-{clamped,reinhard}.png`: the SDR chain's 8-bit encode, and the
10-bit PQ encode decoded back for viewing (PNG cannot carry HDR, so these are what the chain's pixels
mean, not what a panel shows).

`KOLVIR_SPIKE_PRESENT_FORCE_HDR_FAILURE=1` (with the self-test) makes the harness treat a successful
`SetColorSpace1` as `DXGI_ERROR_UNSUPPORTED`, so the "stay in SDR and say why" path can be seen. It
prints that it did that — it never reports a failure it did not have. You do not need this; it exists
because the machine the harness was built on accepts the PQ colour space on a display that cannot show
it, so the failure path would otherwise go untested.
