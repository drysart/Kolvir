# SkParagraph RichLabel

`RichLabel` can shape, break, lay out, hit test, select and paint through Skia's SkParagraph engine
instead of its original fragment tokenizer. SkiaSharp 4.154.0 ships neither managed SkParagraph
bindings nor native SkParagraph/HarfBuzz/ICU symbols, so Kolvir carries a small companion native
library, `kolvir_skparagraph`, pinned to the exact mono/skia revision SkiaSharp uses. RichLabel keeps
its public control API and falls back to the legacy fragment engine whenever the companion library
cannot be loaded or the feature switch is off.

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

- `include/kolvir_skparagraph.h` — C ABI v1 (pointer-free structs for styles, metrics, rects, glyph
  info, paint runs, typeface info, build/ABI probes, and a debug live-paragraph counter).
- `src/kolvir_skparagraph.cpp` — SkParagraph/SkShaper/SkUnicode wrapper, per-thread font collection
  ownership, platform font manager creation, recording `ParagraphPainter`, cached line metrics.
- `skia.pin` — SkiaSharp `4.154.0` (`skia_sharp_source_commit`), mono/skia commit
  `993e88f35c9d107669824cf5575c002964e4b087`, ICU commit `d578f2e8b7bd5938e21cfb6bf15c079e0aa5b738`,
  and baseline GN args.
- `patches/skia-no-round-line-height.patch` — one-line `Run.h` line-height fix.
- `gn/kolvir_skparagraph.fragment` — shared-library target added to the Skia checkout.
- `build.ps1` / `build.sh` — checkout, sync, ICU fetch, patch, GN/Ninja build, artifact staging,
  optional package staging.
- `runtimes.txt` — desktop RIDs: `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`,
  `linux-musl-x64`, `linux-musl-arm64`, `osx-x64`, `osx-arm64`.

### Threading and ownership

SkParagraph objects are not shared between threads. `SkParagraphNative` keeps one native
`FontCollection` per thread (`[ThreadStatic]`) keyed by `FontManager.Epoch`, so a font-registry
change invalidates all thread collections lazily. A paragraph is owned by the thread that builds,
lays out and disposes it.

Background pre-measure builds its paragraph on a ThreadPool worker, then the UI thread finishes
layout, replays paint and disposes it. `SkParagraphPreMeasureWidth` is 480 logical pixels (a typical
chat column width) so pre-measure does real line breaking instead of creating one very long line.
Measured Skia behaviour: paragraphs with many style runs contend heavily inside Skia when many are
laid out concurrently. `PrepareForPreMeasure` therefore gates pre-measure: paragraphs with at least
32 style spans use a pool of 2 concurrent layouts, while ordinary four-span messages use up to
`ProcessorCount`. This keeps span-heavy parallel pre-measure from regressing below synchronous
layout.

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
- Fallback switch: `AppContext` switch `Kolvir.RichLabel.SkParagraph=false` or environment variable
  `KOLVIR_RICHLABEL_SKPARAGRAPH=0` forces the legacy fragment engine. Missing/unloadable native also
  falls back to the legacy engine automatically.

## Testing and parity

- Existing `tests/core/Kolvir.Tests/Core/RichLabelTests.cs` suite (layout geometry, wrapping, line
  spacing, alignment, selection, hit testing, inline controls, spans, baselines, painting) runs
  unchanged against the SkParagraph backend when the native is staged. Targeted run with the native
  active: 53 passed / 0 skipped; full core suite: 1580 passed / 1 skipped.
- New tests: `ARichLabelPaintsItsGlyphs` verifies actual ink reaches the bitmap;
  `TheSkParagraphBackendLoadsWhenItsNativeIsStaged` asserts the native loads; and
  `SkParagraphNativeTests` covers concurrent per-thread paragraph layout/paint, paragraph lifetime
  via the native live counter, parallel RichLabel layout/selection matching serial layout, and
  span-heavy pre-measure matching synchronous layout through the heavy-span concurrency gate.
- Native-absent behavior is tested by running with `KOLVIR_RICHLABEL_SKPARAGRAPH=0` (RichLabel tests
  excluding the load assertion: 50 passed / 2 skipped), and native tests mark themselves inconclusive
  when the companion library is missing so local and CI runs without the artifact still exercise the
  legacy fallback.
- Packaging was validated with `dotnet pack -p:KolvirSkParagraphRequireNatives=true` after staging
  `native/runtimes/win-x64/native/`: the package carries `buildTransitive/Kolvir.SkParagraph.targets`,
  `native/kolvir-skparagraph/runtimes.txt`, and `runtimes/win-x64/native/{kolvir_skparagraph.dll,icudtl.dat}`.

## Performance measurements

Benchmark: `tools/richlabel-bench` (`--engine skparagraph|legacy`, `--style-spans`, `--labels`,
`--words`, `--runs`). Results on a 16-logical-core Windows x64 machine, Release, median of 3 runs,
including attach and first measure at 480 px:

| Workload | Engine | Synchronous | Parallel pre-measure |
| --- | --- | ---: | ---: |
| 100 labels × 120 alternating style spans (unique text) | Legacy fragments | 21 ms | 10 ms |
| 100 labels × 120 alternating style spans (unique text) | SkParagraph | 150 ms | 114 ms |
| 200 labels × 100 words × 4 spans (unique text) | Legacy fragments | 19 ms | 6 ms |
| 200 labels × 100 words × 4 spans (unique text) | SkParagraph | 78 ms | 29 ms |

Interpretation: SkParagraph improves parallel pre-measure scaling for ordinary multi-span messages
(2.7× faster than synchronous on the 4-span workload), while span-heavy messages pay HarfBuzz
shaping per style run and are several times slower than the legacy width-only measure cache (the
legacy engine does not shape; it measures cached glyph widths). Limiting span-heavy pre-measure
concurrency keeps SkParagraph's parallel path 1.3× faster than its own synchronous path (10 ms
attach + 98 ms measure median) instead of 3–4× slower under Skia contention. The benchmark prints
attach, pending-premeasure and measure phases separately.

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
| Companion `kolvir_skparagraph.dll` (Skia subset + SkParagraph/SkShaper/HarfBuzz/ICU) | 4,679,680 | 2,162,280 |
| ICU `icudtl.dat` (Windows loose data) | 10,876,560 | 4,618,913 |
| Custom SkiaSharp replacement with SkParagraph (combined `libSkiaSharp.dll` + `ksp_*` ABI; codecs/SVG/GL/D3D/Vulkan/Skottie enabled, Graphite/Dawn disabled) | 6,608,896 | 2,998,571 |
| Companion Debug build | 15,212,032 | 4,105,228 |
| Companion Release optimize-size build (`skia_enable_optimize_size=true`) | 3,812,352 | 1,784,999 |

Consumer footprint (win-x64):

- Official SkiaSharp + companion: 12,903,776 + 4,679,680 + 10,876,560 = **28,460,016 raw /
  12,002,508 gzip**. The companion needs its own statically linked Skia copy and ICU data.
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
  3.8 MB raw / 1.8 MB gzip (about 18.5% smaller than the normal Release companion), making it the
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
- The pre-measure width (480) and heavy-span threshold (32) are empirically chosen; tune with the
  benchmark if real chat layouts differ.
