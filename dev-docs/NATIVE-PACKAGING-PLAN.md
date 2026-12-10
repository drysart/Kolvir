# The native packaging plan

Status: **built.** `Kolvir.Feature.Audio` ships a Rust render thread as a native library, and this
document is the record of how it reaches a consumer's machine. It is written after the fact for the
parts that exist and it is explicit about the parts that do not, because the decisions below are the
kind that are cheap to read and expensive to rediscover: three of them (D4, D6, D7) were measurements,
not choices.

Paths are relative to the repository root unless they say otherwise.

## What ships

`Kolvir.Feature.Audio.csproj` packs one package, and beside its three `lib/` folders it carries:

```
buildTransitive/Kolvir.Feature.Audio.targets     the copy, embed and publish targets
native/runtimes.txt                              the RID list this package was built against
runtimes/win-x64/native/kolvir_audio.dll
runtimes/win-arm64/native/kolvir_audio.dll
runtimes/linux-x64/native/libkolvir_audio.so
runtimes/linux-arm64/native/libkolvir_audio.so
runtimes/linux-musl-x64/native/libkolvir_audio.so
runtimes/linux-musl-arm64/native/libkolvir_audio.so
runtimes/osx-x64/native/libkolvir_audio.dylib
runtimes/osx-arm64/native/libkolvir_audio.dylib
```

Nothing in `runtimes/` is a dependency group: a native asset is not part of one, which is why a
package with a hole in this tree would install, compile and start on the platform that is missing
and then have no arithmetic to play a sound with. That silence is what D2 and D9 exist to break.

The item group that packs the tree is spelled with forward slashes, and that is not cosmetic: a glob
written with backslashes matched nothing when `dotnet pack` ran on the macOS runner, so the first
attempt at this shipped four of them and the arm64 macOS consumers would have had no sound. The
check in D3 caught it on the pull request, which is the whole argument for having it.

## D1: `runtimes/<rid>/native/`, one artifact per RID

The NuGet convention for a runtime-specific asset, so a RID-specific build and a RID-specific publish
get the right one by the SDK's own resolution rather than by a target of ours. The alternative - one
library beside the assembly, chosen at build time - cannot work: the assembly is portable and the
library is not, so one package would carry one platform's sound for all three.

The list is the platforms Kolvir has a backend for, times the two architectures a desktop ships on, and
for Linux it is two lists rather than one: glibc and musl are separate RIDs with no relationship in the
RID graph, so a musl consumer is never handed a glibc library. That is worth the extra artifacts
rather than the alternative, because a glibc object on musl fails to load with a message that reads
like a corrupt file. The musl artifacts are built on Alpine, where the compiler already targets musl
and alsa-lib is an `apk` - a Rust musl cdylib built on a glibc host links its libc statically instead,
which is not what an Alpine application expects of a shared object.

Alpine alone was not enough, and the way it failed is worth recording because nothing anywhere said so:
musl targets link `crt-static` by default, and a static target has no shared objects, so rustc does
not fail. It warns `dropping unsupported crate type `cdylib` for target `x86_64-unknown-linux-musl``,
builds the rlib, and reports the profile finished. Cargo calls that success and the package is left
with no library to carry. `.cargo/config.toml` turns crt-static off for both musl triples, which makes
the library link against the host's musl dynamically - also the only kind an Alpine process can load,
since one carrying its own libc would put a second allocator in the process that `dlopen`s it. The
build checks the resulting `NEEDED` entry rather than trusting the flag.

Not listed, and deliberately: any platform a backend does not exist for, where a UI toolkit is not
going to run anyway. Adding one is D8.

## D2: the build asset is one file, for both routes

`src/features/Kolvir.Feature.Audio/native/kolvir-audio.targets` is imported by `Directory.Build.targets`
for every project in this repository **and** packed as `buildTransitive/Kolvir.Feature.Audio.targets`.
Every target in it is conditioned on which route it is on:

- In this repository, the crate is here, so `_KolvirBuildAudioNative` runs cargo for the host and
  copies `native/kolvir-audio/target/release/<file>` into `$(OutDir)`.
- In a package, `$(KolvirAudioCrateDirectory)Cargo.toml` does not exist, so nothing is compiled, and
  the copy/embed targets work from the package's own `runtimes/` tree, one folder up from
  `buildTransitive/`.

One file rather than two that have to agree. The alternative was a second copy of the embed and
publish targets under `buildTransitive/`, which is the arrangement most packages use and which fails
the way duplicated MSBuild always fails: one side learns a fix and the other keeps the bug, and the
difference only shows up on the platform nobody is testing. `src/core/Kolvir/buildTransitive/
Kolvir.targets` already has this shape for Skia, and this file follows it.

## D3: one RID list, three readers

`native/runtimes.txt` is `<dotnet RID> <rust triple>` per line, and it is read by:

- `.github/workflows/audio-natives.yml`, which builds one artifact per line,
- `Kolvir.Feature.Audio.csproj`, which packs whatever was staged under `native/runtimes/`, and
- `.github/actions/pack-nuget/check-package-layout.py --rids <file>`, which opens the built package
  and fails it if a RID in the list has no `runtimes/<rid>/native/<file>`, or if the package carries
  a RID the list does not name.

The third reader is the one that matters: the first two agreeing is what makes a package, and the
third is what proves they did. A workflow leg that quietly stopped producing an artifact leaves the
package one platform short, and nothing else in the build notices.

## D4: two output shapes, and the loader searches both
Measured, because the SDK's behaviour is not obvious from any document and the loader has to match it:

| build | where `kolvir_audio.dll` ends up |
|---|---|
| a package reference, portable build | beside the executable **and** under `runtimes/win-x64/native/` |
| a package reference, `RuntimeIdentifier=win-x64` | beside the executable only, flattened |
| in this repository, cargo builds it | beside the executable (`$(OutDir)`) |

Neither location is on the default DllImport search path when it is the `runtimes/` one: the runtime
probes the application's directory and the system's, not a per-RID tree inside the output.
`KolvirAudioNative.Locate` therefore resolves the library by path, in order: beside the executable,
then `runtimes/<RuntimeInformation.RuntimeIdentifier>/native/`, and only then an embedded archive. Both
shapes are covered, which is why a consumer needs no build-time copy target for the portable case -
the SDK has already put the file where the second location looks.

The portable shape is also the one `dotnet test` runs in, which is why the ABI rows in
`tests/features/Kolvir.Feature.Audio.Tests/Native/KolvirAudioAbiTests.cs` are the first ones that
would catch a broken delivery: they import from the crate, so the library has to be findable beside
the test host for any of them to pass, and that is a property of the build rather than of the test.

## D5: a single-file publish needs the loose copy

A portable `PublishSingleFile` publish bundles managed assemblies into one file and extracts native
ones to a temporary folder at startup, which is not where `Locate` looks. The publish list therefore
carries the library as its own file with `ExcludeFromSingleFile=true`, so a single-file publish is the
executable plus one loose `kolvir_audio.*` - measured: a portable single-file publish of a
package-consuming console application produced `Consumer.exe` (75,989,167 bytes) and
`kolvir_audio.dll` (377,856 bytes) beside it, and ran.

A NativeAOT publish is the other half and needs no loose file at all: D6.

That copy is not added blindly. A `RuntimeIdentifier`-specific publish already has the library at the
top of the publish folder - the same place, from the SDK's own resolution - so adding it again is not a
harmless second copy but `NETSDK1152: Found multiple publish output files with the same relative path`,
which fails the publish outright. `_KolvirAudioIncludeNativeInPublish` therefore drops its copy when
`ResolvedFileToPublish` already holds an entry at the relative path it would use, which is true for
exactly that shape and false for the two above. Found by consuming the package rather than by any
build in this repository, because a project reference never presents the library as a `runtimes/`
asset in the first place; `packages.yml`'s `consume` job publishes all four shapes from the packed
package so the distinction is covered.

## D6: the macOS artifact is linked to be shippable

Two flags in `native/kolvir-audio/.cargo/config.toml`, both from measurements on the macOS host and
neither visible from the crate's source:

- cargo's default install name is an absolute path into the build machine's `target/release`, so a
  library shipped as built carries `/Users/<builder>/...` with it. A package must not ship that, hence
  `-Wl,-install_name,@rpath/libkolvir_audio.dylib`.
- a macOS `.app` bundle re-identifies every dylib it publishes with `install_name_tool`, and that
  fails with "larger updated load commands do not fit" unless the library was linked with header pad.
  An application that merely references the feature then cannot publish at all, hence
  `-Wl,-headerpad_max_install_names`.

## D7: a NativeAOT publish carries exactly one library, inside the executable

The same arrangement Skia and HarfBuzz use, and for the same reason: one executable is the premise of
the publish, so a library cannot sit beside it. The build picks **one** file - the artifact cargo just
built in this repository, or this package's `runtimes/<host RID>/native/`, or what the SDK resolved for
the RID being published, in that order - gzips it, embeds it as `Kolvir.Feature.Audio.Native.<file>.gz`,
and keeps every loose copy out of the publish output. `KolvirAudioNative` extracts it to
`%LOCALAPPDATA%\Kolvir\native\audio\<version>-<size>\` (and the equivalents on Linux and macOS) and
redirects the imports at it.

Exactly one is an invariant, not a consequence: a package carries eight RIDs, the archive is embedded
under a name the loader looks up, so two copies would travel as one file and a silent choice about
which. `_KolvirAudioLocateNative` fails the publish when its candidate list holds more than one, naming
them. The `Tests` workflow then asserts the other end of it on the demo's own publish: no `kolvir_audio.*`
beside the executable, no `runtimes/` tree in the output, exactly one archive in the intermediate folder,
and that archive decompressing to the host's artifact byte for byte - which is what would catch another
RID's library being the one that got folded in rather than this RID's.

Measured end to end from a package, cold cache: the publish folder held `Consumer.exe` and
`Consumer.pdb` and nothing else, and running it produced
`%LOCALAPPDATA%\Kolvir\native\audio\1.0.0.0-2c083\kolvir_audio.dll` and `renderer=Native`. Measured in
this repository: the demo publishes to a ~30.6 MB executable with no loose `kolvir_audio.dll` and one
180 KB archive inside it, which is what the `Tests` workflow asserts on every pull request.

macOS is excluded from the embed, as it is for HarfBuzz: a `net10.0-macos` publish is an `.app`
bundle that already carries its natives as loose files, and folding a library into an executable
inside a bundle breaks code signing for no gain.

## D8: adding a RID

One line in `native/runtimes.txt`, and a leg in `audio-natives.yml` if the platform is not one of the
three operating systems the matrix runs on, or not an architecture and libc the runner can host or
emulate. Nothing in the package project or the build assets changes: the artifact's file name comes
from the RID's prefix and its package path comes from the folder it was staged in, so
`runtimes/<rid>/native/<file>` is the whole contract. The pack check then refuses a package that does
not have all of them, which is how a half-added RID fails a pull request rather than a consumer.

## D9: the pack refuses a package with no library in it

`dotnet pack` produces a plausible package without any `runtimes/` folder, so the project fails at
`GenerateNuspec` when `$(KolvirAudioRequireNatives)` is set - which the pack action sets, and nothing
else does. A developer packing locally without staging the artifacts gets the message that names the
workflow and the cargo command, rather than a package that plays a sound on their machine and
nowhere else. The check in D3 is the second gate: it looks at the package that was actually built,
which is the only thing that can catch a RID that was staged and then dropped.

## D10: the default renderer is native, with the walk as the floor

The point of packaging an artifact per RID was to make this possible: a context renders natively unless
something says otherwise, and `KolvirAudioNative.TryLoad` is the question that decides it.

- **Nobody asked:** native when the library loads, the managed walk when it does not. The second case
  is a machine the package carries nothing for - musl, or an architecture nobody built - and it is a
  context that plays in managed code rather than an application that will not start.
- **Asked for one:** `KOLVIR_AUDIO_NATIVE=1` or `=0`, or the `Kolvir.Feature.Audio.NativeRenderer`
  AppContext switch, forces either. An explicit request for the native renderer is not answered with a
  fallback: it throws the loader's reason instead, because a caller that said which one it wanted is
  the one caller a silent substitution would mislead.
- **The fallback is visible.** `AudioContext.NativeRendererUnavailableReason` is null when the native
  renderer is in use, null when the walk was asked for, and the loader's own sentence - the file, the
  folders, the RID - when this build has no library. The demo's Audio page shows it on the renderer
  label, so a fallback is something a person sees rather than something the samples quietly absorb.

The order of preference is not a matter of taste: native is the destination of the port, and the walk
is what keeps a platform the artifacts do not cover from being a platform where the audio feature
cannot be loaded at all. Deciding it per context rather than per assembly is the same rule the switch
already followed - a context is rendered one way for its whole life.

`KOLVIR_AUDIO_NATIVE=0` is now the only way to reach the walk on a platform that has a library, which
makes it the thing that would rot unnoticed: the `Tests` workflow runs the whole audio suite a second
time with it set, on all three operating systems.

## What is verified, and how

- `dotnet pack` of the feature with one staged RID produces exactly
  `runtimes/win-x64/native/kolvir_audio.dll`, `buildTransitive/Kolvir.Feature.Audio.targets` and
  `native/runtimes.txt`.
- With the staged tree removed, the pack fails with the D9 message.
- A console application consuming the **packed** feature, on a cold NuGet cache: builds, resolves the
  library, reports `RendererKind.Native`; its portable single-file publish (D5) and its NativeAOT
  single-file publish (D7) both run and both report `Native`.
- The same again against a package the **CI** built rather than a local one (`pr.501`): the `.nupkg`
  holds every artifact in the list, and, and an application that restores only from
  that file builds, runs and reports `Native`, and its NativeAOT publish extracts
  `...\Kolvir\native\audio\1.0.0.0-2c0de\kolvir_audio.dll` and runs. That is the check that the
  workflow's legs and the project's item group agree, which is the thing that was wrong the first
  time.
- In this repository: 287 audio tests in both renderer modes, the whole solution builds with no
  warnings, and the demo's NativeAOT publish folds the crate in (D7).
- Every RID in the list is built by `audio-natives.yml` on the platform it is for, and the pack job
  refuses to pack until every artifact in the list is present.

## Not done

- **The `cpal` device sink has not been exercised against hardware.** The default feature set builds
  it on every RID the package carries, and every managed test drives the graph through the null sink, so the artifact
  links and loads - but a release that claims device output on arm64 Linux is claiming something
  nobody has listened to.
- **The artifacts are not cached in CI.** Every leg builds the crate from nothing on every pull
  request; a `Swatinem/rust-cache` step keyed on the crate directory and the target would take most of
  that away, and was left out until the matrix is known to be green on all three operating systems.
- **The managed walk has not been deleted.** It is D10's floor and the reference the parity cases
  compare against. Removing it means deciding what a platform with no artifact does instead, which is
  the next question rather than part of this one.
