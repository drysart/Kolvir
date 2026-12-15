#!/usr/bin/env bash
# Builds the SkParagraph companion native from the pinned mono/skia revision.
#
# Usage: native/kolvir-skparagraph/build.sh [--rid <rid>] [--debug] [--optimize-size]
#                                            [--skia-cache <dir>] [--out <dir>] [--skip-sync]
#                                            [--stage-package]
set -euo pipefail

script_dir=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
repo_root=$(cd "$script_dir/../.." && pwd)

rid=${RID:-}
debug=0
optimize_size=0
skia_cache="$script_dir/.cache/skia"
out_dir=""
skip_sync=0
skip_build=0
stage_package=0

while [ $# -gt 0 ]; do
  case "$1" in
    --rid) rid=$2; shift 2 ;;
    --debug) debug=1; shift ;;
    --optimize-size) optimize_size=1; shift ;;
    --skia-cache) skia_cache=$2; shift 2 ;;
    --out) out_dir=$2; shift 2 ;;
    --skip-sync) skip_sync=1; shift ;;
    --skip-build) skip_build=1; shift ;;
    --stage-package) stage_package=1; shift ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done

if [ -z "$rid" ]; then
  if [ "$(uname -s)" = "Darwin" ]; then
    if [ "$(uname -m)" = "arm64" ]; then rid=osx-arm64; else rid=osx-x64; fi
  else
    if [ "$(getconf LONG_BIT)" = "64" ]; then
      musl_suffix=
      if ldd --version 2>&1 | grep -qi musl || ls /lib/ld-musl-* >/dev/null 2>&1; then
        musl_suffix=-musl
      fi
      if [ "$(uname -m)" = "aarch64" ] || [ "$(uname -m)" = "arm64" ]; then
        rid=linux${musl_suffix}-arm64
      else
        rid=linux${musl_suffix}-x64
      fi
    else
      echo "unsupported host architecture" >&2; exit 1
    fi
  fi
fi
[ -n "$out_dir" ] || out_dir="$script_dir/artifacts/$rid"

pin_value() { sed -n "s/^$1=[[:space:]]*//p" "$script_dir/skia.pin" | head -n 1; }
skia_commit=$(pin_value mono_skia_commit)
icu_commit=$(pin_value ku_icu_commit)
# The trailing GN args line in skia.pin contains everything after "=" including spaces.
gn_pinned=$(pin_value gn_args)

case "$rid" in
  win-*) target_os=win ;;
  osx-*) target_os=mac ;;
  linux-*) target_os=linux ;;
  *) echo "unsupported RID: $rid" >&2; exit 1 ;;
esac
case "$rid" in
  *x64) target_cpu=x64 ;;
  *arm64) target_cpu=arm64 ;;
  *) echo "unsupported architecture in RID: $rid" >&2; exit 1 ;;
esac

if [ ! -d "$skia_cache/.git" ]; then
  mkdir -p "$(dirname "$skia_cache")"
  git clone --filter=blob:none https://github.com/mono/skia.git "$skia_cache"
fi
git -C "$skia_cache" fetch --all --tags >/dev/null
if ! git -C "$skia_cache" checkout --force "$skia_commit" >/dev/null 2>&1; then
  git -C "$skia_cache" fetch origin "$skia_commit"
  git -C "$skia_cache" checkout --force FETCH_HEAD
fi
git -C "$skia_cache" checkout --force -- .

if [ "$skip_sync" -eq 0 ] || [ ! -d "$skia_cache/third_party/externals/harfbuzz" ]; then
  (cd "$skia_cache" && python3 tools/git-sync-deps)
fi

icu_dir="$skia_cache/third_party/externals/icu"
if [ ! -f "$icu_dir/common/icudtl.dat" ]; then
  if [ -d "$icu_dir/.git" ]; then
    git -C "$icu_dir" fetch origin "$icu_commit"
    git -C "$icu_dir" checkout --force FETCH_HEAD
  else
    mkdir -p "$(dirname "$icu_dir")"
    git clone https://chromium.googlesource.com/chromium/deps/icu.git "$icu_dir"
    git -C "$icu_dir" fetch origin "$icu_commit"
    git -C "$icu_dir" checkout --force FETCH_HEAD
  fi
fi

git -C "$skia_cache" checkout --force -- modules/skparagraph/src/Run.h modules/skparagraph/src/TextLine.cpp modules/skshaper/src/SkShaper_harfbuzz.cpp BUILD.gn
git -C "$skia_cache" apply "$script_dir/patches/skia-no-round-line-height.patch"
git -C "$skia_cache" apply "$script_dir/patches/skia-thread-local-harfbuzz-face-cache.patch"
git -C "$skia_cache" apply "$script_dir/patches/skia-skip-line-metrics-styles.patch"

tool_dir="$skia_cache/tools/kolvir_skparagraph"
mkdir -p "$tool_dir/include" "$tool_dir/src"
cp "$script_dir/include/kolvir_skparagraph.h" "$tool_dir/include/kolvir_skparagraph.h"
cp "$script_dir/src/kolvir_skparagraph.cpp" "$tool_dir/src/kolvir_skparagraph.cpp"
if ! grep -q 'BEGIN KOLVIR SKPARAGRAPH SHIM' "$skia_cache/BUILD.gn"; then
  printf '\n' >> "$skia_cache/BUILD.gn"
  cat "$script_dir/gn/kolvir_skparagraph.fragment" >> "$skia_cache/BUILD.gn"
fi

out_gn="$skia_cache/out/$rid"
if [ "$skip_build" -eq 0 ]; then
  [ -x "$skia_cache/bin/gn" ] || "$skia_cache/bin/fetch-gn"
  [ -x "$skia_cache/third_party/ninja/ninja" ] || "$skia_cache/bin/fetch-ninja"

  is_debug=false
  [ "$debug" -eq 0 ] || is_debug=true
  official=false
  # Start from the pinned release GN args, then adjust platform-specific font manager options and
  # the requested configuration. The pin line is documented as the desktop Linux/Windows baseline.
  args="is_debug=$is_debug is_component_build=false is_official_build=$official target_os=\"$target_os\" target_cpu=\"$target_cpu\""
  args="$args skia_use_icu=true skia_use_system_icu=false skia_use_harfbuzz=true skia_use_system_harfbuzz=false"
  args="$args skia_enable_skparagraph=true skia_enable_skunicode=true skia_enable_skshaper=true"
  args="$args skia_enable_ganesh=true skia_enable_graphite=false skia_enable_spirv_validation=false skia_use_gl=false skia_use_vulkan=false skia_use_direct3d=false"
  args="$args skia_enable_skottie=false skia_enable_svg=false skia_use_libjpeg_turbo_decode=false skia_use_libjpeg_turbo_encode=false"
  args="$args skia_use_libpng_decode=false skia_use_libpng_encode=false skia_use_libwebp_decode=false skia_use_libwebp_encode=false"
  args="$args skia_use_zlib=false skia_use_expat=false skia_use_partition_alloc=false skia_enable_tools=false"
  args="$args skia_enable_fontmgr_custom_empty=false skia_enable_fontmgr_custom_directory=false skia_enable_fontmgr_custom_embedded=false"
  case "$target_os" in
    win) args="$args skia_use_freetype=false skia_enable_fontmgr_win=true skia_enable_fontmgr_win_gdi=false" ;;
    linux) args="$args skia_use_freetype=true skia_use_fontconfig=true skia_enable_fontmgr_fontconfig=true" ;;
    mac) args="$args skia_use_freetype=false skia_use_fonthost_mac=true" ;;
  esac
  if [ "$optimize_size" -eq 1 ]; then
    [ "$debug" -eq 0 ] || { echo "--optimize-size requires a release build" >&2; exit 2; }
    args="$args skia_enable_optimize_size=true"
  fi
  (cd "$skia_cache" && ./bin/gn gen "out/$rid" --args="$args")
  (cd "$skia_cache" && ./third_party/ninja/ninja -C "out/$rid" kolvir_skparagraph)
fi

case "$target_os" in
  win) source_name=libkolvir_skparagraph.dll; staged_name=kolvir_skparagraph.dll ;;
  mac) source_name=libkolvir_skparagraph.dylib; staged_name=$source_name ;;
  *) source_name=libkolvir_skparagraph.so; staged_name=$source_name ;;
esac
built="$out_gn/$source_name"
[ -f "$built" ] || { echo "build did not produce $built" >&2; exit 1; }

mkdir -p "$out_dir"
cp "$built" "$out_dir/$staged_name"
if [ "$target_os" = win ]; then
  cp "$skia_cache/third_party/externals/icu/common/icudtl.dat" "$out_dir/icudtl.dat"
fi
if [ "$stage_package" -eq 1 ]; then
  pkg="$repo_root/src/core/Kolvir/native/runtimes/$rid/native"
  mkdir -p "$pkg"
  cp "$out_dir"/* "$pkg"/
fi
echo "Staged $staged_name ($(wc -c < "$out_dir/$staged_name") bytes) for $rid in $out_dir"
