# kolvir_skparagraph

A small native library that wraps Skia's SkParagraph, SkShaper, HarfBuzz and ICU for Kolvir's
`RichLabel`, exposed through the C ABI in `include/kolvir_skparagraph.h`.

SkiaSharp 4.154.0 ships neither managed SkParagraph bindings nor Skia symbols for paragraph shaping
in `libSkiaSharp`; its native builds set `skia_use_harfbuzz=false` and `skia_use_icu=false`. This
library is built from the exact `mono/skia` revision SkiaSharp 4.154.0 uses (`skia.pin`) and
statically links the Skia subset it needs.

## Build

The cache and artifacts directories are ignored.

```powershell
native/kolvir-skparagraph/build.ps1            # host RID, release
native/kolvir-skparagraph/build.ps1 -StagePackage
```

```bash
native/kolvir-skparagraph/build.sh             # host RID, release
```

A clean build clones `mono/skia` at `mono_skia_commit`, runs `tools/git-sync-deps`, fetches ICU at
`ku_icu_commit`, applies the patches in `patches/` (line-height rounding fix, thread-local HarfBuzz
face cache, skip per-line style metrics), injects the GN fragment in `gn/` and builds
`//:kolvir_skparagraph`. The artifact is staged under `artifacts/<rid>/`. `-StagePackage`
additionally copies it to `src/core/Kolvir/native/runtimes/<rid>/native/` for packing.

`icudtl.dat` is only needed as a loose file on Windows: Skia's Windows ICU loader (`SkLoadICU`)
looks for it beside the executable or the loaded `kolvir_skparagraph` module. Other platforms embed
ICU data into the shared library.

## Patches

- `patches/skia-no-round-line-height.patch` removes the integer rounding of paragraph line heights
  (`InternalLineMetrics::height()`). SkiaParagraph rounds each line height up to a whole pixel and
  derives the baseline from that rounded height, which shifts mixed-size baselines by up to half a
  pixel and makes a drop shift the baseline. Without the rounding, SkParagraph's line boxes and
  baselines match Kolvir's existing `RealizedFont` metrics exactly (registered faces use unhinted
  linear metrics).
- `patches/skia-thread-local-harfbuzz-face-cache.patch` makes `SkShaper_harfbuzz`'s face cache and
  mutex `thread_local`. The upstream global mutex was held for every style-run shape call and
  serialized concurrent pre-measure across workers.
- `patches/skia-skip-line-metrics-styles.patch` skips the per-line `std::map` of style metrics when
  the companion only needs line geometry; the shim requests the style parts only when needed.

All three are applied by the build scripts to the cache checkout after resetting the touched files.

## Paint bridge

The managed side paints through recorded draw commands rather than serialized `SKPicture` bytes.
SkParagraph paints into a `ParagraphPainter` in this library, which records compact glyph runs
(typeface family/style + glyph ids + positions + colour + size + origin), axis-aligned rects and
lines, plus the typefaces those runs need. Managed RichLabel replays those commands with SkiaSharp
`SKTextBlob`s, rects and lines.

This avoids Skia's `SKPicture::serialize`, which writes full typeface bytes into the picture
(`kDoIncludeData`): a paragraph using a system fallback face (for example emoji) produced a
13 MB picture in the spike, while the recorded command list has no font payload and resolves
typefaces from Kolvir's font registry or the system font manager. It also avoids passing Skia
object pointers between two different Skia shared libraries.

## Design, testing and size report

The full design, API/behaviour notes, benchmark table, size trade-off and open questions live in
[`dev-docs/SKPARAGRAPH-RICHLABEL.md`](../../dev-docs/SKPARAGRAPH-RICHLABEL.md). Summary for the
Windows x64 release build (gzip level 9):

| Artifact | Raw | Gzip |
| --- | ---: | ---: |
| Official `libSkiaSharp.dll` win-x64 | 12,903,776 | 5,221,315 |
| Official `libSkiaSharp.dll` win-arm64 | 11,060,576 | 4,662,444 |
| Official `libSkiaSharp.dll` win-x86 | 11,178,848 | 4,844,198 |
| Official `libSkiaSharp.so` linux-x64 | 12,262,408 | 4,776,582 |
| Official `libSkiaSharp.so` linux-arm64 | 12,136,728 | 4,620,228 |
| Official `libSkiaSharp.so` linux-musl-x64 | 12,387,800 | 4,831,417 |
| Official `libSkiaSharp.so` linux-musl-arm64 | 12,251,040 | 4,709,410 |
| Official `libSkiaSharp.dylib` osx (universal) | 15,913,120 | 7,301,780 |
| Companion `kolvir_skparagraph.dll` win-x64 | 4,682,752 | 2,175,350 |
| ICU `icudtl.dat` (Windows) | 10,876,560 | 4,618,913 |
| Custom SkiaSharp replacement with SkParagraph (win-x64, Graphite/Dawn disabled) | 6,608,896 | 2,998,571 |

Official SkiaSharp + companion on win-x64 is 28.46 MB raw / 12.02 MB gzip (12.90 + 4.68 + 10.88 MB
raw). The measured custom SkiaSharp replacement (one library exporting both the SkiaSharp C ABI and
the `ksp_*` ABI, Graphite/Dawn disabled) is 17.49 MB raw / 7.62 MB gzip with the same ICU data: it
removes the duplicate Skia copy and the separate companion DLL, at the cost of replacing SkiaSharp's
native package for every RID and matching its full feature/font-manager profile. The ICU payload
(10.9 MB raw / 4.6 MB gzip) is the largest single addition either way. See the design note for
Debug/optimize-size numbers and the feature caveat.
