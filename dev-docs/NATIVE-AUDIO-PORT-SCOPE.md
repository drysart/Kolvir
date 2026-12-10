# Moving the audio implementation into Rust - scope

Status: scoping. Companion to [NATIVE-PACKAGING-PLAN.md](NATIVE-PACKAGING-PLAN.md), which covers how a
native library reaches a consumer; this covers what the library would have to contain.

The decision this document works from: **the whole implementation of the audio library moves to
Rust, and C# keeps only the application-facing API.** Worklets are the one deliberate exception - Rust
calls back into C# to run a worklet body - and the price of that exception is measured rather than
assumed.

## Why it is the whole implementation and not just the thread

The prototype's measurement is in `native/kolvir-audio/README.md` ("The shipping graph"). Under a
forced gen2 storm, a native render thread that called into the managed graph missed 23-32 of ~370
block deadlines on Windows and gave up 68-79% of them on macOS; a managed worklet that only zeroed
the block missed as many as the full graph did. The single arrangement that never missed a deadline
on either machine was the one with **no managed code on the thread** - never more than a few hundred
microseconds, storm or calm, in every run.

So the conclusion is not "move the thread", it is "move the block's work". A native engine that calls
back into C# for the graph would reproduce the arrangement that measured worst. A native engine that
does the graph itself is the only version of this that delivers what the prototype was for.

## What the implementation is today, measured

| area | files | lines | moves? |
| --- | --- | --- | --- |
| `common/Graph` (walk, buffers, params, nodes) | 51 | 8,915 | yes |
| `common/Formats` (WAV, raw PCM, clip factory) | 19 | 2,271 | yes |
| `common/Streaming` | 2 | 208 | yes |
| `common/Native` (the ABI binding) | 5 | 575 | it *is* the seam |
| `windows/` + `macos/` + `linux/` sinks | 9 | 2,592 | replaced by `cpal` |

Within `common/Graph`: `Nodes/` is 4,571 lines over 18 node types, `GraphRenderer` 627,
`AudioParamTimeline` 424, `AudioParam` 298, `AudioNodeCore` 368, `WaveTableBank` 270, `ChannelMixer`
229, `CommandRing` 150, `Fft` 136, `AudioContext` 271, `RealtimeDriver` 364, `OfflineDriver` 122.

The suite that would have to stay green: 172 `[TestMethod]` methods in
`tests/features/Kolvir.Feature.Audio.Tests`, 179 cases at run time, pinning sample values at 1e-6.

## What moves, and what stays in C#

**Stays:** the public API. The 18 node classes, `AudioContext` and its lifecycle, `AudioParam`'s
scheduling methods, `AudioBuffer`, the format-provider seam (`IAudioFormatProvider` is an application
extension point), the streaming wrappers, and `AudioProcessor` / `AudioWorkletNode<T>`.

**Moves:** the render walk and the node ordering, the per-port plane arenas, parameter automation and
its per-frame resolution, every node's DSP body, the wave tables and the FFT, the WASM-style channel
mixing, the format decoders, the stream ring, the platform sinks, and the engine's own thread and
pacing (which the prototype already has).

The good news is that the split already exists in this codebase. Every public node is a sealed class
that implements `IAudioNode` and delegates to an internal `AudioNodeCore`; `AudioNodeCore` owns the
ports, planes, parameters and edges, and each node's arithmetic lives in a private
`XxxProcessor : AudioProcessor`. So the C# façade does not have to be invented - it has to be
*rerouted*: `AudioNodeCore` becomes a handle plus a command sender, and `AudioProcessor` bodies
disappear into Rust. For scale, `GainNode.cs` is 136 lines and its processor is about 40 of them;
most of a node file is API, validation and delegation.

Two things this rules out, and they are the ones worth arguing about:

- **A per-block call into C# is not available to any node.** `StreamSourceNode` is already built this
  way - its header says the render thread never decodes, waits or allocates, and a feeder thread fills
  a bounded ring - so it ports as-is, with the ring becoming native memory and the feeder staying C#
  because it owns the application's `Stream`. Any node that wanted to call back per block would
  reintroduce the measured cost; the answer is a ring, not a callback.
- **Worklets keep the callback, and pay for it.** That is the owner's stated limitation, and it is now
  a number: a C# worklet in a native engine was 13-19 ms worst-block with 5-9% of blocks late on
  Windows under the storm, and 50-68% late on macOS. A native worklet registration - a function
  pointer and user state, which the ABI already takes - is the path to document as preferred.

## The seam the ABI has to carry

The prototype settled four of these; the rest are new work.

| what crosses | shape | state |
| --- | --- | --- |
| engine lifecycle | `create`/`start`/`stop`/`destroy` with a `size`-versioned options struct | exists |
| parameters | per-frame ramp posted to the engine; the engine resolves values per frame | exists |
| buffers | native planes owned by the engine, surfaced to C# as spans | exists (`NativeAudioMemory`) |
| worklet | function pointer plus user state, called per block | exists, tested |
| **graph mutation** | commands posted to a ring the render thread drains (connect, disconnect, start, stop, set param, dispose) | new, mirrors today's `CommandRing` |
| **node state** | readback for `AudioParam.Value`, `CurrentTime`, positions, ended flags: a small snapshot struct, not a call per field | new |
| **events** | started / ended / sink-lost, drained by the C# side when it polls | new |
| **streams** | a ring of frames the C# feeder writes into, with a published read/write frontier | new, mirrors `AudioStreamRing` |
| **formats** | decode stays behind the C# provider seam; the samples reach Rust as bytes in a buffer | new |

The design constraint that shapes all of it: no C# call may happen per block, and no struct may be
allocated per block. A snapshot-and-drain model rather than a callback model.

## Slices, with estimates

Estimates are from the line counts and the shape above, not from a trial run - treat them as
±40%. They assume one engineer who knows the existing graph and the DSP.

| slice | content | C# involved | estimate |
| --- | --- | --- | --- |
| S0 | native graph walk, port planes, node ordering, command ring, automation, parameter resolution | ~2,100 | 4-6 weeks |
| S1 | the simple nodes: Gain, ConstantSource, StereoPanner, ChannelSplitter, ChannelMerger, Destination | ~750 | 1-2 weeks |
| S2 | filters: Biquad, IIR, WaveShaper, Delay, Convolver | ~1,300 | 3-5 weeks |
| S3 | sources: Oscillator with PeriodicWave and WaveTableBank, AudioBufferSource | ~850 | 2-3 weeks |
| S4 | Analyser with FFT, DynamicsCompressor | ~570 | 1-2 weeks |
| S5 | formats, decoders, the clip factory, and the stream ring on native memory | ~2,500 | 4-6 weeks |
| S6 | the three platform sinks on `cpal`, device enumeration, layouts, latency reporting | ~2,600 | 3-5 weeks |
| S7 | the C# façade: every public type rerouted onto handles and commands | ~6,000 rewritten | 6-8 weeks |

Roughly **24-37 weeks for one engineer**, or 14-20 weeks with two working the seams in parallel (S0
first, then S1-S4, then S5 and S6 side by side, S7 last). That is the honest band: this is a rewrite
of a shipping library, not an addition to it.

## Parity is the real deliverable

The suite is the specification, and it is unusually good for this: it asserts sample values, not
behaviour, so it can be run unchanged against a native implementation through a switch. Three things
make parity harder than the line count suggests:

1. **Float ordering.** Biquad and IIR coefficients, the FFT's twiddles, the delay line's
   interpolation and the mixer's summation order all produce values that differ in the last bits when
   the expressions are reassociated. The tests pin 1e-6 in most places; the fix is to write the Rust
   the way the C# is written rather than the way it reads best, and to keep that discipline documented
   per node.
2. **Golden renders.** `OfflineAudioContext` renders deterministically, which is a bit-for-bit
   comparison harness nobody has built. It should exist before S1, so every ported node lands against
   a recorded render of the same graph from the current implementation.
3. **The seams that stay managed are the ones the tests exercise least.** A feeder thread, a command
   ring and a snapshot drain are all new code with no existing tests; the prototype's ABI tests are
   four cases. This is where time goes if it goes anywhere.

## Risks that are not scheduling

- **AOT and trimming.** The façade has to stay AOT-compatible - the demo publishes with NativeAOT -
  which means no reflection over the new handle types and no `Marshal.PtrToStructure` in a hot path.
- **Debugging.** Once the bodies are native there is no managed stack for a render problem; tracing
  has to come out through the ABI deliberately.
- **Two sources of truth for automation.** `AudioParam`'s scheduling API must post commands and keep
  computing nothing, or the two halves will disagree about a ramp's value at a frame. That is true
  today by construction and has to stay true.
- **Format providers.** They are application extension points, so a decoder written by an application
  stays managed. That is fine (decoding is not per block) but it means the "entire implementation"
  excludes any provider the application supplies, by design.
- **The platform halves disappear**, which deletes 2,592 lines and the `Vortice.XAudio2` dependency -
  the only package dependency the feature has - and it simplifies packaging: no managed
  per-platform half, one native per OS, which is what NATIVE-PACKAGING-PLAN.md already assumes.

## What to do first

S0 alone, behind the existing suite, with S1's Gain node as the only node - a graph that renders
gain, mixed to the destination, compared against the current implementation's own output. That is
the smallest thing that proves the walk, the planes, the command ring, the automation and the marshalling
all at once, and it is also the point at which the estimates above stop being estimates.

## Open questions

- **O5. Streaming feeder ownership.** The feeder is C# because the application's `Stream` is. It can
  run on its own thread (today's shape) or on the pool; that decision belongs with the rewrite, not
  with this scope.
- **O6. Whether a C# worklet is allowed in a context that is otherwise native.** The measurement says
  the cost is real and large. Keeping it as a documented limitation is a product decision, and
  refusing it outright would be a different library.
- **O7. Whether OfflineAudioContext ports at the same time.** It is 122 lines of driver over the same
  renderer, so it is nearly free once S0 exists - but it is also the parity harness, which argues for
  it being part of S0 rather than after it.
