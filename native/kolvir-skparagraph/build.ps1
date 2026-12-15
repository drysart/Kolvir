<#
.SYNOPSIS
Builds the SkParagraph companion native library from the pinned mono/skia revision.

.DESCRIPTION
This is a local developer entry point and the body of the Windows CI leg. It checks out the pinned
Skia commit into a cache (default native/kolvir-skparagraph/.cache/skia), syncs dependencies,
fetches ICU at the pinned revision, applies the Skia compatibility/threading patches, copies the
C ABI shim into the checkout and builds the GN target `kolvir_skparagraph`. The resulting library (and
icudtl.dat on Windows) is staged under native/kolvir-skparagraph/artifacts/<rid>/.

The cache and artifacts directories are ignored by git. A clean checkout needs network access once;
subsequent runs reuse the cache.
#>
[CmdletBinding()]
param(
    [string]$Rid = '',
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',
    [switch]$OptimizeSize,
    [string]$SkiaCache = '',
    [string]$OutDir = '',
    [switch]$SkipSync,
    [switch]$SkipBuild,
    [switch]$StagePackage
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Resolve-Path (Join-Path $scriptDir '..\..')
if ([string]::IsNullOrWhiteSpace($Rid)) {
    $Rid = [System.Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
}
if ([string]::IsNullOrWhiteSpace($SkiaCache)) {
    $SkiaCache = Join-Path $scriptDir '.cache\skia'
}
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $scriptDir "artifacts\$Rid"
}

$pin = @{}
Get-Content (Join-Path $scriptDir 'skia.pin') | ForEach-Object {
    if ($_ -match '^\s*([a-zA-Z0-9_]+)\s*=\s*(.+?)\s*$') {
        $pin[$Matches[1]] = $Matches[2].Trim()
    }
}
$skiaCommit = $pin['mono_skia_commit']
$icuCommit = $pin['ku_icu_commit']

$targetOs = switch -Regex ($Rid) {
    '^win-' { 'win' }
    '^osx-' { 'mac' }
    '^linux-' { 'linux' }
    default { throw "Unsupported RID '$Rid'." }
}
$targetCpu = switch -Regex ($Rid) {
    'x64$' { 'x64' }
    'arm64$' { 'arm64' }
    'x86$' { 'x86' }
    default { throw "Unsupported architecture in RID '$Rid'." }
}
$isWindowsTarget = $targetOs -eq 'win'
$isLinuxTarget = $targetOs -eq 'linux'

function Invoke-Native {
    param([string]$FilePath, [string[]]$Arguments, [string]$WorkingDirectory = '')
    if ($WorkingDirectory) {
        Push-Location $WorkingDirectory
    }
    try {
        & $FilePath @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "$FilePath $($Arguments -join ' ') failed with exit code $LASTEXITCODE"
        }
    }
    finally {
        if ($WorkingDirectory) {
            Pop-Location
        }
    }
}

function Ensure-SkiaCheckout {
    if (!(Test-Path (Join-Path $SkiaCache '.git'))) {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $SkiaCache) | Out-Null
        Invoke-Native git @('clone', '--filter=blob:none', 'https://github.com/mono/skia.git', $SkiaCache)
    }

    Invoke-Native git @('-C', $SkiaCache, 'fetch', '--all', '--tags') | Out-Null
    try {
        Invoke-Native git @('-C', $SkiaCache, 'checkout', '--force', $skiaCommit)
    }
    catch {
        Invoke-Native git @('-C', $SkiaCache, 'fetch', 'origin', $skiaCommit)
        Invoke-Native git @('-C', $SkiaCache, 'checkout', '--force', 'FETCH_HEAD')
    }
    Invoke-Native git @('-C', $SkiaCache, 'checkout', '--force', '--', '.')

    if (!$SkipSync -or !(Test-Path (Join-Path $SkiaCache 'third_party\externals\harfbuzz'))) {
        $python = 'python3'
        if ([System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([System.Runtime.InteropServices.OSPlatform]::Windows)) {
            $python = 'python'
        }
        Invoke-Native $python @('tools/git-sync-deps') $SkiaCache
    }

    $icuDir = Join-Path $SkiaCache 'third_party\externals\icu'
    if (!(Test-Path (Join-Path $icuDir 'common\icudtl.dat'))) {
        if (Test-Path (Join-Path $icuDir '.git')) {
            Invoke-Native git @('-C', $icuDir, 'fetch', 'origin', $icuCommit)
            Invoke-Native git @('-C', $icuDir, 'checkout', '--force', 'FETCH_HEAD')
        }
        else {
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $icuDir) | Out-Null
            Invoke-Native git @('clone', 'https://chromium.googlesource.com/chromium/deps/icu.git', $icuDir)
            Invoke-Native git @('-C', $icuDir, 'fetch', 'origin', $icuCommit)
            Invoke-Native git @('-C', $icuDir, 'checkout', '--force', 'FETCH_HEAD')
        }
    }
}

function Apply-Shim {
    # Reset the patched sources to the pin before applying the patches so repeated runs are clean.
    Invoke-Native git @('-C', $SkiaCache, 'checkout', '--force', '--', 'modules/skparagraph/src/Run.h', 'modules/skparagraph/src/TextLine.cpp', 'modules/skshaper/src/SkShaper_harfbuzz.cpp', 'BUILD.gn')

    Invoke-Native git @('-C', $SkiaCache, 'apply', (Join-Path $scriptDir 'patches\skia-no-round-line-height.patch'))
    Invoke-Native git @('-C', $SkiaCache, 'apply', (Join-Path $scriptDir 'patches\skia-thread-local-harfbuzz-face-cache.patch'))
    Invoke-Native git @('-C', $SkiaCache, 'apply', (Join-Path $scriptDir 'patches\skia-skip-line-metrics-styles.patch'))

    $toolDir = Join-Path $SkiaCache 'tools\kolvir_skparagraph'
    New-Item -ItemType Directory -Force -Path (Join-Path $toolDir 'include'), (Join-Path $toolDir 'src') | Out-Null
    Copy-Item (Join-Path $scriptDir 'include\kolvir_skparagraph.h') (Join-Path $toolDir 'include\kolvir_skparagraph.h') -Force
    Copy-Item (Join-Path $scriptDir 'src\kolvir_skparagraph.cpp') (Join-Path $toolDir 'src\kolvir_skparagraph.cpp') -Force

    $buildGn = Join-Path $SkiaCache 'BUILD.gn'
    $contents = Get-Content $buildGn -Raw
    if ($contents -notmatch 'BEGIN KOLVIR SKPARAGRAPH SHIM') {
        $fragment = Get-Content (Join-Path $scriptDir 'gn\kolvir_skparagraph.fragment') -Raw
        Add-Content -Path $buildGn -Value "`n$fragment" -Encoding UTF8
    }
}

function Get-GnArgs {
    $argsList = [System.Collections.Generic.List[string]]::new()
    $argsList.Add("is_debug=$($Configuration -eq 'Debug')")
    $argsList.Add('is_component_build=false')
    $argsList.Add('is_official_build=false')
    $argsList.Add("target_os=`"$targetOs`"")
    $argsList.Add("target_cpu=`"$targetCpu`"")
    foreach ($arg in @(
        'skia_use_icu=true',
        'skia_use_system_icu=false',
        'skia_use_harfbuzz=true',
        'skia_use_system_harfbuzz=false',
        'skia_enable_skparagraph=true',
        'skia_enable_skunicode=true',
        'skia_enable_skshaper=true',
        'skia_enable_ganesh=true',
        'skia_enable_graphite=false',
        'skia_enable_spirv_validation=false',
        'skia_use_gl=false',
        'skia_use_vulkan=false',
        'skia_use_direct3d=false',
        'skia_enable_skottie=false',
        'skia_enable_svg=false',
        'skia_use_libjpeg_turbo_decode=false',
        'skia_use_libjpeg_turbo_encode=false',
        'skia_use_libpng_decode=false',
        'skia_use_libpng_encode=false',
        'skia_use_libwebp_decode=false',
        'skia_use_libwebp_encode=false',
        'skia_use_zlib=false',
        'skia_use_expat=false',
        'skia_use_partition_alloc=false',
        'skia_enable_tools=false',
        'skia_enable_fontmgr_custom_empty=false',
        'skia_enable_fontmgr_custom_directory=false',
        'skia_enable_fontmgr_custom_embedded=false'
    )) {
        $argsList.Add($arg)
    }

    if ($isWindowsTarget) {
        $argsList.Add('skia_use_freetype=false')
        $argsList.Add('skia_enable_fontmgr_win=true')
        $argsList.Add('skia_enable_fontmgr_win_gdi=false')
    }
    elseif ($isLinuxTarget) {
        $argsList.Add('skia_use_freetype=true')
        $argsList.Add('skia_use_fontconfig=true')
        $argsList.Add('skia_enable_fontmgr_fontconfig=true')
    }
    else {
        $argsList.Add('skia_use_freetype=false')
        $argsList.Add('skia_use_fonthost_mac=true')
    }

    if ($OptimizeSize) {
        if ($Configuration -eq 'Debug') {
            throw 'OptimizeSize requires -Configuration Release.'
        }
        $argsList.Add('skia_enable_optimize_size=true')
    }

    return ($argsList -join ' ')
}

function Invoke-Build {
    $isWindowsHost = [System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([System.Runtime.InteropServices.OSPlatform]::Windows)
    $gn = Join-Path $SkiaCache 'bin\gn'
    if ($isWindowsHost) { $gn += '.exe' }
    if (!(Test-Path $gn)) {
        Invoke-Native (Join-Path $SkiaCache 'bin\fetch-gn') @()
    }
    $ninja = Join-Path $SkiaCache 'third_party\ninja\ninja'
    if ($isWindowsHost) { $ninja += '.exe' }
    if (!(Test-Path $ninja)) {
        Invoke-Native (Join-Path $SkiaCache 'bin\fetch-ninja') @()
    }

    $outName = $Rid
    $outDirGn = "out/$outName"
    $gnArgs = Get-GnArgs
    Invoke-Native $gn @('gen', $outDirGn, "--args=$gnArgs") $SkiaCache
    Invoke-Native $ninja @('-C', $outDirGn, 'kolvir_skparagraph') $SkiaCache
    return Join-Path $SkiaCache "$outDirGn"
}

Ensure-SkiaCheckout
Apply-Shim
$gnOut = Join-Path $SkiaCache "out/$Rid"
if (!$SkipBuild) {
    $gnOut = Invoke-Build
}

$sourceName = 'libkolvir_skparagraph.so'
if ($isWindowsTarget) { $sourceName = 'libkolvir_skparagraph.dll' }
elseif ($targetOs -eq 'mac') { $sourceName = 'libkolvir_skparagraph.dylib' }
$built = Join-Path $gnOut $sourceName
if (!(Test-Path $built)) {
    throw "The build did not produce $built."
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$stagedName = if ($isWindowsTarget) { 'kolvir_skparagraph.dll' } else { $sourceName }
Copy-Item $built (Join-Path $OutDir $stagedName) -Force
if ($isWindowsTarget) {
    $icuData = Join-Path $SkiaCache 'third_party\externals\icu\common\icudtl.dat'
    if (!(Test-Path $icuData)) {
        throw "ICU data is missing at $icuData; the Windows native needs icudtl.dat beside it at runtime."
    }
    Copy-Item $icuData (Join-Path $OutDir 'icudtl.dat') -Force
}

if ($StagePackage) {
    $packageDir = Join-Path $repoRoot "src\core\Kolvir\native\runtimes\$Rid\native"
    New-Item -ItemType Directory -Force -Path $packageDir | Out-Null
    Copy-Item (Join-Path $OutDir '*') $packageDir -Force
}

$bytes = (Get-Item (Join-Path $OutDir $stagedName)).Length
Write-Host "Staged $stagedName ($bytes bytes) for $Rid in $OutDir"
