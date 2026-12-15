# SkParagraph RichLabel

`RichLabel` can shape, break, lay out, hit test, select and paint through Skia's SkParagraph engine
instead of its original fragment tokenizer. SkiaSharp 4.154.0 ships neither managed SkParagraph
bindings nor native SkParagraph/HarfBuzz/ICU symbols, so Kolvir carries a small companion native
library, `kolvir_skparagraph`, pinned to the exact mono/skia revision SkiaSharp uses. RichLabel keeps
its public control API.

The fragment engine remains the default. SkParagraph is opt-in and is used only when the switch is
on and the companion library loads; otherwise RichLabel uses the fragment engine. The reason is
measured, not conservative: on the Latin chat labels this control is built for, initial attach with
SkParagraph is still 2.5–6× slower than the fragment engine even after the native contention fixes
below, because SkParagraph has to HarfBuzz-shape every style run while the fragment engine reads
cached glyph advances. See [Performance measurements](#performance-measurements).

## What changes behind the public API

The public surface of `RichLabel` is unchanged: `Text`, `Spans`, `AddText`, `AddSpan`, `AddLink`,
`AddInlineControl`, `ClearSpans`, `WrapText`, `LineSpacing`, `TextAlign`, `Font`, `PreMeasureEnabled`,
`PreMeasureMinTextLength`, `HasPendingPreMeasure`, `SpanAt`, `GetSelectionOffset`,
`GetSelectionRects`, `TryGetBaseline`, `Measure`, span click/hover/press events, and the existing
span styles.

With SkParagraph active:

- Shaping, bidi resolution, grapheme clustering, line breaking, ellipsis/max-line handling and line
  metrics come from SkParagraph + SkShaper + HarfBuzz + ICU rather than the fragment engine.
- A paragraph is built from the same per-span style inputs (`FontFamily`, `FontSize`, `Weight`,
  `Italic`, colour, underline, strikethrough, vertical shift). Kolvir's positive-up
  `VerticalShift` is converted to SkParagraph's positive-down `baselineShift` by negating it.
- Inline controls are represented by SkParagraph placeholders with the measured control size; a
  size change triggers a SkParagraph rebuild/relayout. The managed control itself is still arranged
  and painted by Kolvir.
- Paint is replayed through SkiaSharp: SkParagraph paints into a recording `ParagraphPainter` in the
  companion library, which stores compact glyph runs (typeface metadata, glyph ids, positions,
  colour, size, origin), axis-aligned rects and lines. Managed `RichLabel` replays those with
  `SKTextBlob`, rect and line draws. This deliberately avoids `SKPicture::serialize`, which embeds
  full typeface bytes (a 13 MB picture in the feasibility spike when an emoji fallback face was
  used); the recorded list carries no font payload and resolves typefaces from Kolvir's
  `FontRegistry` or the platform font manager.

### Accepted semantics differences

The fragment engine and SkParagraph are different text engines, so a few edge behaviours change
where SkParagraph has better/defined Unicode behaviour:

- Positions passed to `SpanAt`, `GetSelectionOffset` and `GetSelectionRects` are UTF-16 offsets, as
  before, but SkParagraph snaps selection ranges and glyph positions to grapheme clusters. Selection
  boxes for combining marks/emoji clusters can cover the whole cluster rather than a code unit.
- Line box heights and baselines come from SkParagraph's line metrics. The pinned Skia patch removes
  SkParagraph's integer rounding of line height (`InternalLineMetrics::height()`), keeping mixed-size
  and shifted runs on Kolvir's exact baseline arithmetic.
- Skipped `\r` in source text is normalized before building the paragraph, and source-to-paragraph
  offsets are mapped back for hit testing (`\r` has no paragraph character).
- `TryGetBaseline` returns the first paragraph line's baseline at the arranged width, with the same
  block placement rules as the legacy path.
- Painting through the recorded bridge currently covers glyph runs, rects and lines. SkParagraph's
  `drawPath` decoration callback is not recorded (the standard underline/strikethrough decoration
  paths used by this pin are drawn as rects/lines); custom path-based decorations are ignored.

## Native companion library

`native/kolvir-skparagraph/` contains:

- `include/kolvir_skparagraph.h` — C ABI v2 (pointer-free structs for styles, metrics, rects, glyph
  info, paint runs, typeface info, build/ABI probes, bulk line metrics and a debug live-paragraph
  counter).
- `src/kolvir_skparagraph.cpp` — SkParagraph/SkShaper/SkUnicode wrapper, per-thread font collection
  ownership, platform font manager creation, recording `ParagraphPainter`, cached line metrics,
  thread-local Skia strike caches, `fakeMissingFontStyles(false)` to match Kolvir's no-synthetic-
  bold/italic behaviour, and lazily style-loop-free line metrics.
- `skia.pin` — SkiaSharp `4.154.0` (`skia_sharp_source_commit`), mono/skia commit
  `993e88f35c9d107669824cf5575c002964e4b087`, ICU commit `d578f2e8b7bd5938e21cfb6bf15c079e0aa5b738`,
  and baseline GN args.
- `patches/skia-no-round-line-height.patch` — one-line `Run.h` line-height fix.
- `patches/skia-thread-local-harfbuzz-face-cache.patch` — makes `SkShaper_harfbuzz`'s face cache
  and its mutex per-thread; the upstream global mutex serialized every style-run shape call.
- `patches/skia-skip-line-metrics-styles.patch` — skips the per-line style-run map build when the
  companion only asks for line geometry; the shim requests the full style metrics only when needed.
- `gn/kolvir_skparagraph.fragment` — shared-library target added to the Skia checkout.
- `build.ps1` / `build.sh` — checkout, sync, ICU fetch, patch, GN/Ninja build, artifact staging,
  optional package staging.
- `runtimes.txt` — desktop RIDs: `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`,
  `linux-musl-x64`, `linux-musl-arm64`, `osx-x64`, `osx-arm64`.

### Threading and ownership

SkParagraph objects are not accessed concurrently. `SkParagraphNative` keeps one native
`FontCollection` per thread (`[ThreadStatic]`) keyed by `FontManager.Epoch`, so a font-registry
change invalidates all thread collections lazily. Background pre-measure builds and first-lays out a
paragraph on a ThreadPool worker, then hands that paragraph sequentially to the UI thread, which
may relayout it at the real width, records/replays paint and disposes it. The underlying
`FontCollection` is reference-counted by the Skia paragraph, so the sequential handoff stays valid
after the worker returns to the pool.

`SkParagraphPreMeasureWidth` is 480 logical pixels (a typical chat column width) so pre-measure does
real line breaking instead of creating one very long line. There is no span-count concurrency gate
any more; the earlier regression above four workers was not caused by worker count and is fixed at
the source:

- Skia's glyph strike cache is global by default, and SkParagraph/SkShaper's HarfBuzz callbacks call
  `SkFont::getBounds`/`getWidth`/`getMetrics` through `SkStrikeCache::fLock`, serializing workers.
  The shim sets `gSkUseThreadLocalStrikeCaches_IAcknowledgeThisIsIncrediblyExperimental = true`,
  making strike caches per-thread.
- `SkShaper_harfbuzz` cached HarfBuzz faces behind a global mutex and created a new sub-font inside
  the lock for every style run; the thread-local patch removes that shared mutex and cache.
- `ParagraphStyle::setFakeMissingFontStyles(false)` stops SkParagraph synthesizing bold/italic faces
  the legacy engine never synthesized, and the line-metrics patch plus the bulk
  `ksp_paragraph_get_line_metrics_all` call remove a per-line `std::map` build and the managed
  O(lines × spans) P/Invoke loop.
- Measuring at a new width now relayouts the existing paragraph in place (`RelayoutSkLayout`)
  instead of building a new one. SkParagraph's `ParagraphCache` ignores width, so an in-place
  relayout reuses the shaped runs; measured relayout for 100 heavy labels fell from 134 ms (fresh
  cold-collection rebuild after parallel pre-measure) to 15–16 ms.

Native probe scaling for 100 labels × 120 alternating style spans × 2 words (16 logical cores,
per-thread collections, Release; layout sum grows with contention but wall time scales):

| Worker degree | Wall | Layout sum |
| ---: | ---: | ---: |
| 1 | 124 ms | 105 ms |
| 2 | 76 ms | 115 ms |
| 4 | 44 ms | 120 ms |
| 8 | 30 ms | 139 ms |
| 16 | 32 ms | 201 ms |

A shared `FontCollection` was slower than per-thread collections at degree 8 (39 ms versus 30 ms),
so the per-thread collection design stays. The ThreadPool naturally ramps near the degree-8 optimum;
degree 16 adds builder/addText work and strike-cache memory pressure without improving wall time.

### Loading, packaging and fallback

- Managed loader: `src/core/Kolvir/Core/SkParagraphNative.cs`. It probes `kolvir_skparagraph` beside
  the application, under `runtimes/<rid>/native`, via `KOLVIR_SKPARAGRAPH_LIBRARY`, or extracts the
  gzip-embedded copy from a single-file/AOT executable into the local app-data cache.
- Windows needs a loose `icudtl.dat` beside the executable/library; `kolvir-skparagraph.targets`
  copies it beside runnable projects, embeds it gzipped for AOT/single-file builds and includes
  loose natives in publish output. Other platforms embed ICU data into the shared library.
- Package packing is controlled by `Kolvir.csproj` (`buildTransitive\Kolvir.SkParagraph.targets`,
  `native\kolvir-skparagraph\runtimes.txt`, and `native\runtimes\*\native\*` staged by
  `build.ps1 -StagePackage` / `build.sh --stage-package`).
- Engine selection: the fragment engine is the default. Set `AppContext` switch
  `Kolvir.RichLabel.SkParagraph=true` or environment variable `KOLVIR_RICHLABEL_SKPARAGRAPH=1` to
  opt into SkParagraph. Missing/unloadable native, or a switch value other than `1`/`true`/`on`,
  falls back to the legacy fragment engine automatically. A process chooses once at static init.

## Testing and parity

- The default test run exercises the fragment engine (its default) and the native companion's ABI
  tests: 1,578 passed / 4 skipped (the 3 SkParagraph-engine-only tests and the macOS-only skip).
- The same RichLabel/SkParagraph integration tests run under `KOLVIR_RICHLABEL_SKPARAGRAPH=1` in CI
  and locally. Targeted classes with the switch forced: 54 passed / 0 skipped; the focused
  RichLabel/SkParagraph/layout/input class filter CI runs: 175 passed / 0 skipped. Running the whole
  core suite with the switch forced passed 1,580 / skipped 1 apart from an unrelated flaky allocation
  test (`InputRoutingTests.ARoutedPointerMovesAllocationDoesNotGrowWithThePath`) that passes on its
  own and is not touched by this work.
- New tests: `ARichLabelPaintsItsGlyphs` verifies actual ink reaches the bitmap;
  `TheSkParagraphBackendLoadsWhenItsNativeIsStaged` asserts the native loads and that the engine
  stays opt-in by default; `SkParagraphNativeTests` covers concurrent per-thread paragraph
  layout/paint, paragraph lifetime via the native live counter, parallel RichLabel layout/selection
  matching serial layout, span-heavy pre-measure matching synchronous layout, and in-place relayout
  at a new width reusing the paragraph without leaking.
- Native-absent behavior: the native direct tests mark themselves inconclusive when the companion
  library is missing; the default run exercises the legacy fallback across the whole RichLabel suite.
- Packaging was validated with `dotnet pack -p:KolvirSkParagraphRequireNatives=true` after staging
  `native/runtimes/win-x64/native/`: the package carries `buildTransitive/Kolvir.SkParagraph.targets`,
  `native/kolvir-skparagraph/runtimes.txt`, and `runtimes/win-x64/native/{kolvir_skparagraph.dll,icudtl.dat}`.

## Performance measurements

Benchmark: `tools/richlabel-bench` (`--engine skparagraph|legacy`, `--style-spans`, `--labels`,
`--words`, `--span-words`, `--runs`, `--profile`, `--paint`, `--relayout`). Results on a
16-logical-core Windows x64 machine, Release, median of 3 runs, including attach and first measure
at 480 px (the startup "Scaling" probe runs before the timer and is not included):

| Workload | Engine | Synchronous | Parallel pre-measure | Parallel speedup |
| --- | --- | ---: | ---: | ---: |
| 100 labels × 120 alternating style spans × 2 words (unique text) | Legacy fragments | 22 ms | 9 ms | 2.6× |
| 100 labels × 120 alternating style spans × 2 words (unique text) | SkParagraph | 136 ms | 31 ms | 4.4× |
| 200 labels × 100 words × 4 spans (unique text) | Legacy fragments | 19 ms | 8 ms | 2.4× |
| 200 labels × 100 words × 4 spans (unique text) | SkParagraph | 73 ms | 20 ms | 3.6× |

The SkParagraph heavy parallel path improved from 114 ms before the fixes to 31 ms (3.7×), and the
default 4-span parallel path from 29 ms to 20 ms. It is still 2.5–3.4× slower than legacy parallel
and 3.8–6.2× slower synchronously, so the fragment engine remains the default.

### Profile breakdown (100 heavy labels, sync first measure)

Managed phase profile for the SkParagraph path (`--profile`, sums over the 100 labels):

| Phase | Heavy 100 × 120 spans × 2 words | Default 200 × 100 words × 4 spans |
| --- | ---: | ---: |
| request build | 4.1 ms | 5.7 ms |
| native builder | 0.2 ms | 0.4 ms |
| addText (120 / 4 spans per label) | 8.8 ms | 1.5 ms |
| build() | 1.1 ms | 0.3 ms |
| layout (shape + break) | 108.0 ms | 62.8 ms |
| finish (line metrics copy) | 6.1 ms | 5.1 ms |
| paint (record + replay) | 80 ms (26.7 + 51.9) | 44 ms (13.2 + 29.6) |
| relayout to 400 px (in-place) | 16 ms (13.2 native layout) | 8 ms (6.3 native layout) |
| total measure | 130 ms | 77 ms |

Native probe isolation on the same heavy text/width shows where the 108 ms layout goes:

- plain or colour-only spans (one coalesced shaping run): 67–68 ms layout, 9.9 ms addText;
- alternating weight/italic (120 style runs per label): 104–106 ms layout, 9.8 ms addText;
- `build()`/metrics: under 1.5 ms; line metrics after the skip-styles patch: ~0 ms.

So the cost is dominated by HarfBuzz shaping all glyphs and re-shaping each style run; per-run
overhead adds ~36 ms across 12,000 runs and 9–10 ms of `addText`. In parallel, the per-worker phase
sums inflate (layout sum 315 ms for the heavy case) because shaping is CPU-heavy and Skia has some
cross-thread cache traffic, but wall time is 26 ms measure + 7–14 ms attach. The legacy engine does
not shape: it measures cached glyph advances, which is why its sync measure is 18–25 ms and its
relayout is 2 ms even for the heavy case (paint 56–58 ms). SkParagraph's compact paint replay is
comparable for ordinary messages (44–53 ms versus 48 ms legacy) and slower for span-heavy paint
(80 ms versus 58 ms) because each style run becomes a recorded run to replay.

### What was profiled and changed

- Collection/typeface setup was not the bottleneck (per-thread collection create ~0–3 ms, builder
  ~0.2 ms). Per-thread collections remain best: shared collection was slower under parallel load.
- The earlier >4-worker regression came from Skia's global glyph strike cache lock and `SkShaper`'s
  global `HBLockedFaceCache` mutex; both are now thread-local, which is why parallel scaling turned
  from 3–4× slower than serial to 4.1× faster (native probe degree 8: 30 ms versus 124 ms serial).
- `getLineMetrics` was rebuilding a per-line map of style parts and calling a P/Invoke per line
  in managed code; the patch + bulk API cut line metrics from ~110 ms summed to ~6 ms managed finish
  (native metrics ~0 ms).
- Relayout at a new width now reuses the existing paragraph instead of rebuilding; parallel relayout
  dropped from 134 ms to 15 ms and sync relayout from 41 ms to 16 ms.
- Remaining cost is inherent SkParagraph/HarfBuzz shaping for unique text; it cannot be cached
  across labels without sharing shaped runs, and the per-thread placement cache is already what
  makes repeated widths fast. This is why engine selection is opt-in instead of defaulting to
  SkParagraph.

## Native library size consequences (SkiaSharp 4.154.0)

Official SkiaSharp native sizes (cached NuGet package, Release) and gzip level 9:

| RID | Asset | Raw bytes | Gzip bytes |
| --- | --- | ---: | ---: |
| win-x64 | `libSkiaSharp.dll` | 12,903,776 | 5,221,315 |
| win-arm64 | `libSkiaSharp.dll` | 11,060,576 | 4,662,444 |
| win-x86 | `libSkiaSharp.dll` | 11,178,848 | 4,844,198 |
| linux-x64 | `libSkiaSharp.so` | 12,262,408 | 4,776,582 |
| linux-arm64 | `libSkiaSharp.so` | 12,136,728 | 4,620,228 |
| linux-musl-x64 | `libSkiaSharp.so` | 12,387,800 | 4,831,417 |
| linux-musl-arm64 | `libSkiaSharp.so` | 12,251,040 | 4,709,410 |
| osx universal | `libSkiaSharp.dylib` | 15,913,120 | 7,301,780 |

Companion and custom-build measurements (win-x64, Release):

| Artifact | Raw bytes | Gzip bytes |
| --- | ---: | ---: |
| Companion `kolvir_skparagraph.dll` (Skia subset + SkParagraph/SkShaper/HarfBuzz/ICU) | 4,682,752 | 2,175,350 |
| ICU `icudtl.dat` (Windows loose data) | 10,876,560 | 4,618,913 |
| Custom SkiaSharp replacement with SkParagraph (combined `libSkiaSharp.dll` + `ksp_*` ABI; codecs/SVG/GL/D3D/Vulkan/Skottie enabled, Graphite/Dawn disabled) | 6,608,896 | 2,998,571 |
| Companion Debug build | 15,216,640 | 4,139,695 |
| Companion Release optimize-size build (`skia_enable_optimize_size=true`) | 3,803,136 | 1,791,669 |

Consumer footprint (win-x64):

- Official SkiaSharp + companion: 12,903,776 + 4,682,752 + 10,876,560 = **28,463,088 raw /
  12,015,578 gzip**. The companion needs its own statically linked Skia copy and ICU data.
- Custom SkiaSharp replacement (measured configuration): 6,608,896 + 10,876,560 = **17,485,456 raw /
  7,617,484 gzip** — one native library carrying both SkiaSharp's C ABI and the SkParagraph C ABI,
  with no duplicate Skia copy and no companion DLL. This measured build disables Graphite/Dawn,
  which the official SkiaSharp DLL includes (the official DLL's larger size is largely those
  backends and other feature/font-manager variations); a replacement matching every official
  feature would be larger than the 6.6 MB measured number, though still one library instead of two.
- Breakdown of the companion: SkParagraph + SkShaper + HarfBuzz + ICU code (ICU data is the largest
  single component: 10.9 MB raw / 4.6 MB gzip on Windows) plus the Skia text core. Codecs, SVG, GPU
  backends and Skottie are not in the companion.
- Compressed/embedded: Kolvir's single-file/AOT target embeds the gzip bytes of the native and ICU
  data, then extracts them once to the local app-data cache; a framework-dependent app carries loose
  files. Replacing official SkiaSharp means consumers replace one native asset rather than adding a
  second `kolvir_skparagraph` asset, so the embedded/loose file count is lower as well.
- Debug builds are much larger because Skia and the shim keep symbols and optimization off (15.2 MB
  raw / 4.1 MB gzip measured). Release optimize-size enables `skia_enable_optimize_size` and measures
  3.8 MB raw / 1.8 MB gzip (about 18.8% smaller than the normal Release companion), making it the
  recommended shipping configuration. Stripping is platform-dependent: on Linux/macOS
  `strip --strip-unneeded`/`strip -x` can be applied to the shared object after link; on Windows the
  PDB is separate and not staged.

Only win-x64 was built and measured locally; the cross-platform scripts and CI workflow review the
same pinned source for the remaining RIDs, but their artifacts have not been produced on this
machine. `linux-musl-*` requires a musl build host with freetype/fontconfig development packages (or
a fallback font manager configuration) and remains the highest-risk RID.

## Risks and follow-ups

- Non-Windows RIDs (Linux, musl, macOS, arm64) are wired in the scripts/workflow but not locally
  verified; the package/release pipeline should only require all RIDs after that matrix is green.
- Graphite/Dawn parity and shipping a custom SkiaSharp replacement would need a full SkiaSharp
  native package swap (not just an extra DLL) and ABI validation against all SkiaSharp managed
  bindings; the companion approach keeps official SkiaSharp untouched.
- SkParagraph upgrades must update `skia.pin` and the line-height patch together, and rebuild all
  RIDs; the ABI version is checked at load time.
- `RecordingPainter::drawPath` is ignored; if SkParagraph starts using paths for decorations in a
  future revision, the bridge must record them.
- The pre-measure width (480) is empirically chosen; tune with the benchmark if real chat layouts
  differ. The pre-measure width only affects thread-pool line breaking because the paragraph is
  relaid out in place at the arranged width; the shape cache still helps repeat widths.
- SkParagraph is opt-in pending a win on the initial-attach benchmark. If a future Skia revision or
  a custom SkiaSharp build makes shaping cheaper, revisit the default with the benchmark in this
  document. Complex-script labels (Arabic/Indic/emoji sequences) are a candidate for opting in
  per content shape once parity tests for those scripts exist; the current parity suite is ASCII.
