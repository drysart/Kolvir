# kolvir-audio — prototype, not shipping code

An exploration of moving the realtime audio render thread out of the CLR and into Rust, keeping a
versioned C ABI that C# drives. The question it exists to answer: **does a collection pause move the
thread that holds the device's deadline, and does taking that thread out of the CLR stop it?**

The answer, measured on this machine, is yes and yes — a gen2 storm costs the managed render thread
two orders of magnitude and blows the block deadline, and costs the Rust render thread nothing.

## The measurement

`csharp/Probe` runs four arms of two seconds each, twice, against `target/release/kolvir_audio.dll`.
48 kHz, 2 channels, 128 frames per block, so a block has **2.67 ms** of budget. The storm arm runs a
background thread forcing blocking, compacting gen2 collections in a loop (~20,000 per two seconds)
with allocation churn between them.

```
arm                     blocks    max block ns   overruns  render allocs  forced GCs
native, calm #1            755           20700          0              0           0
native, storm #1           756           13000          0              0       19188
managed, calm #1           131         1084600          0              0           0
managed, storm #1          135         5257200          4              0       20000
native, calm #2            756           12600          0              0           0
native, storm #2           756           40800          0              0       20576
managed, calm #2           134          119700          0              0           0
managed, storm #2          132         2756300          1              0       19849
```

Read the `#2` rows for the managed arm: pass `#1` pays for cold JIT and tiering, so its 1.08 ms is
warm-up, not steady state. Over repeated runs the steady-state managed block costs 26–120 µs and
the stormed one costs 2.8–7.3 ms; the native block costs 11–87 µs **with or without the storm**, and
never allocated and never overran in any arm of any run.

| | steady state | under gen2 storm | overruns |
| --- | --- | --- | --- |
| managed render thread | ~26–120 µs | ~2.8–7.3 ms | 1–4 |
| Rust render thread | ~11–87 µs | ~11–87 µs | 0 |

### What this does and does not prove

- The managed arm is **a stand-in of the same shape** as `RealtimeDriver`, not `RealtimeDriver`
  itself: a block period, a per-frame DSP loop, and one delegate call per block standing in for
  `AudioWorkletNode`. It was not wired to the shipping engine, so this measures the cost of *being
  managed on the render thread*, not the shipping engine's absolute numbers.
- The storm is far more aggressive than a real application (20,000 forced gen2 collections in two
  seconds). The number to trust is the **delta between calm and stormed within the same arm**, not
  the absolute millisecond figures.
- Only the **null sink** was measured. The `cpal` device sink compiles and is behind the `device`
  feature, but no audio hardware was opened, so device latency, callback behaviour and
  `device_latency_us` are **unverified**.
- `render_allocs` counts allocations attributable to the render thread through a global counting
  allocator. It assumes one render thread and no concurrent allocation on other threads — stated in
  `src/alloc_probe.rs`, not proven.
- `overruns` compares the render body against the block's own period. A thread preempted by the
  scheduler outside the render body is not counted.

## Building and running

```pwsh
cargo build --release            # native/kolvir-audio
cargo test --release             # ABI layout, engine end to end, null-handle rejection
cargo clippy --all-targets
cargo fmt --check
cbindgen --config cbindgen.toml --output kolvir_audio.h

dotnet run -c Release --project csharp/Probe -- target/release/kolvir_audio.dll
```

The toolchain is pinned in `rust-toolchain.toml`, which rustup reads when cargo runs inside this
directory, and the test workflow installs the channel it names rather than restating it.
`std::mem::offset_of!` (used by the layout tests) needs rustc 1.77; nothing else here is newer than
that. `cbindgen` regenerates the C header from `src/lib.rs`; the header is checked in so the ABI is
reviewable, it must be regenerated whenever the structs change, and CI fails when it has not been.

## The ABI

Version 1, checked by `kolvir_audio_abi_version()` before anything else.

- **Every boundary struct leads with `size: u32`.** The engine rejects a call whose `size` is
  smaller than the struct it understands, so an older caller can be told no instead of reading past
  the end of its own struct. `tests` in `lib.rs` pins each struct's size by hand — a test that
  recomputed the size from the fields would agree with a mistake.
- **Parameters are resolved per frame by the engine.** `KolvirWorkletCallV1::param_values[param]`
  points at `frames` values, so a worklet gets sample-accurate automation without reimplementing the
  ramp arithmetic. `kolvir_engine_set_param_ramp` is how a ramp is scheduled; `frames = 1` sets a
  value immediately.
- **The worklet function pointer is a parameter, not a struct field.** A nullable function pointer
  inside a `#[repr(C)]` struct has no portable C spelling, and `cbindgen` turns the `Option<T>`
  alias into an opaque struct. Passing it as a parameter emits a real C function pointer, and null
  uninstalls. This is the one place where the header generator shaped the ABI.
- Two sinks: `Device::System` opens the default output through `cpal`, `Device::Null` renders against
  a paced thread with no device behind it. The null sink is what makes the pipeline runnable on a CI
  runner, and it is what every number above used.

## Worklets

`KolvirWorkletProcess` is the preferred path: a native function called in place on the render
thread, with no CLR involved. A C# worklet is possible — the render thread calls back through
`[UnmanagedCallersOnly]` into a `GCHandle` trampoline — and that documented limitation is exactly
what the table above measures.

The managed side of it is `src/features/Kolvir.Feature.Audio/common/Native/`: `ManagedWorklet` is
the trampoline, `KolvirWorkletCall` is a `ref struct` view over the block, and `KolvirAudioEngine`
owns the handle and the worklet's lifetime. Two things the trampoline has to do, and does:

- **Contain exceptions.** An exception escaping an `[UnmanagedCallersOnly]` method aborts the
  process. The trampoline catches, latches the fault, and stops entering the CLR; the engine goes on
  rendering.
- **Warm up before `Start()`.** The first call into managed code on a fresh thread pays for JIT and
  thread attach; on a render thread that is a dropout, not a delay. `InstallWorklet` runs the
  worklet once against a scratch block, on the caller's thread, before the engine is started.

## What keeps it honest

- `rust-toolchain.toml` pins the toolchain, and the test workflow reads the channel out of that file
  rather than restating it, so cargo and the pinned channel cannot disagree.
- The crate's own suite runs on all three CI legs (`cargo test --release --locked`), because the
  struct sizes it pins by hand are a promise about that leg's pointer width.
- `kolvir_audio.h` is generated from `src/lib.rs` and checked in, so one leg regenerates it with a
  pinned cbindgen and diffs - drift between the header and the code fails the build instead of
  surfacing as a wrong number in a worklet.

## Not done

This is an exploration branch. Deliberately absent:

- Per-RID artifact builds, and the packages `dev-docs/NATIVE-PACKAGING-PLAN.md` describes.
- The `cpal` device sink has not been exercised against hardware, so latency reporting and callback
  sizing are unverified.
- The managed binding is a prototype's API surface, not the one this would ship behind: there is no
  `AudioProcessor` / `AudioWorkletNode` shape over it yet, and nothing in the graph selects it.
  `KolvirAudioEngine` and the worklet path are reached only by the tests.

Decide whether to move forward before any of the above is written.
