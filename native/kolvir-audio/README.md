# kolvir-audio — prototype, not shipping code

An exploration of moving the realtime audio render thread out of the CLR and into Rust, keeping a
versioned C ABI that C# drives. The question it exists to answer: **does a collection pause move the
thread that holds the device's deadline, and does taking that thread out of the CLR stop it?**

The answer, measured on this machine, is yes and yes — a gen2 storm costs the managed render thread
two orders of magnitude and blows the block deadline, and costs the Rust render thread nothing. With
one qualifier that the last part of the measurement below makes unarguable: that holds for work that
is itself native. The graph the feature actually ships, called from that thread through a managed
worklet, is no better off than it was on a managed thread — and on one of the two machines this was
measured on, it is worse.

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

### The shipping graph

The arms above render a stand-in. These render the graph the feature actually ships - four filtered
oscillators into a gain, an application's own worklet and the destination - at the block a sink is
handed: two 128-frame quanta, 5.33 ms at 48 kHz. Both graph arms are paced at that cadence, so their
sample counts line up. `graph` is the shipping path, the real `RealtimeDriver` on a managed thread;
`graph+rust` is the native render thread calling that same graph through a managed worklet. Two more
arms say what the difference is made of: `worklet` is a managed worklet that only zeroes the block,
and `static` is that same thing reached through a plain static entry point instead of the per-call
`GCHandle` lookup the binding uses.

Calm, the whole graph renders in 0.10–0.20 ms of that 5.33 ms budget on Windows and 0.02–0.10 ms on
macOS (the first pass on either costs a few milliseconds in JIT of the graph's render path, so the
second pass is the number). Nothing overran, in any arm, without the storm.

With the storm, on both machines - these are the `#1` rows; `#2` is the same shape:

```
storm arms                  overruns / blocks       worst block        forced GCs
                           Windows     macOS     Windows     macOS    Windows     macOS
native, no managed code     0 / 756    0 / 843      9 µs       26 µs    19.5k      26.6k
graph on a managed thread   3 / 376  210 / 375   13.6 ms    154 ms     15.6k     104.9k
managed worklet (noop)     26 / 361   56 / 110   17.5 ms    139 ms     19.3k      27.2k
managed worklet (static)   19 / 369    41 / 68   18.0 ms    113 ms     18.6k      27.4k
graph on the native thread 32 / 358   56 /  82   13.3 ms    140 ms     17.5k      24.4k
```

Two things are stable across both platforms and every run. **The arm with no managed code on the
thread is immune** - tens of microseconds, never an overrun, storm or calm - and **no arrangement
that runs managed code inside the block keeps the deadline**, whatever thread it runs on. On macOS
that is unsparing: 41 overruns of 68 for the trivial worklet, 210 of 375 for the graph on its own
managed thread.

What is *not* stable is the direction of the comparison between the two graph arms. On Windows the
managed thread keeps the deadline and the native thread does not, by a factor of ten; on macOS both
are mostly late and the difference disappears. The macOS storm was six times heavier (105k collections
against 16k for the same two seconds of the same loop), so the two platforms are not measuring the
same pressure - but within each platform the ordering holds, and the host thread is not what decides
it.

The deciding variable looks like how much managed code the block runs: on macOS the 128-frame trivial
stand-in at the top of this file was 6–13% late while the 256-frame graph on the same kind of thread
was 56–67% late. That is consistent with a story where each safepoint a block passes is a chance to
meet a collection in progress, and more managed work means more of them. Two arms make that the
explanation rather than the graph's own cost: `worklet` and `static` only zero a block and are as
late as `graph+rust`.

So moving the *thread* into Rust while the DSP stays managed does not buy immunity - on Windows it
costs it. The `native` arm is what immunity looks like, and it is immune because nothing on it enters
the CLR. That is the shape the engine would need for this to be worth shipping: the block's *work*
native, not just the block's thread.

### What this does and does not prove

- The managed arm is **a stand-in of the same shape** as `RealtimeDriver`, not `RealtimeDriver`
  itself: a block period, a per-frame DSP loop, and one delegate call per block standing in for
  `AudioWorkletNode`. It was not wired to the shipping engine, so this measures the cost of *being
  managed on the render thread*, not the shipping engine's absolute numbers. The graph arms above
  are the real thing; they are also one graph, on one machine, paced by a spin.
- The graph arms' conclusion is an inference from matching distributions, not an observation of a
  mechanism. `static` and `worklet` show that the graph's work and the handle lookup are not what
  costs the deadline, which leaves the transition itself; whether that is a GC-poll handshake, a
  suspension, or both is not something this probe can see.
- The storm is far more aggressive than a real application: the same forcing loop completed ~19,000
  collections in two seconds on Windows and ~105,000 on macOS, so the two platforms are not under
  the same pressure and their millisecond figures are not comparable across. The number to trust is
  the **delta between calm and stormed within the same arm**, and the ordering within a platform.
- Only the **null sink** was measured. The `cpal` device sink compiles and is behind the `device`
  feature, but no audio hardware was opened, so device latency, callback behaviour and
  `device_latency_us` are **unverified**.
- `render_allocs` counts allocations made *by the render thread*, through a per-thread counter in a
  counting allocator. Another thread's allocations are not attributed to it, which is what made it
  usable under a parallel test harness; what it still cannot see is an allocation made inside the
  collector itself or inside the platform's own callback.
- `overruns` compares the render body against the block's own period. A thread preempted by the
  scheduler outside the render body is not counted.

## Building and running

```pwsh
cargo build --release            # native/kolvir-audio
cargo test --release             # ABI layout, engine end to end, allocation probe, the graph walk, automation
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

## The graph

Slice S0 of `dev-docs/NATIVE-AUDIO-PORT-SCOPE.md` - the walk, the port planes, the parameter
resolution and the automation they read - is here. Where the earlier sections used the managed graph as
a *source of load*, this is the managed graph itself, ported against it as the reference:

- the walk and the port planes (`GraphRenderer`'s order, `AudioNodeCore`'s arena per port) in
  `src/graph/mod.rs`, with a node's ports laid out in a fixed arena and each port as wide as the
  renderer says it is that quantum;
- the channel mixer in `src/graph/mixer.rs`, coefficient for coefficient: the specification's
  speaker table for every up-mix and down-mix it names, `Discrete` for a caller who wants channels
  carried across by index, and the table's own fallback for a width it does not name;
- parameter automation in `src/graph/automation.rs`, transcribed expression for expression from
  `AudioParamTimeline.Evaluate`: a ramp starts at the previous event's time and value, a target decays
  from the value in force when it starts, and the `f32`/`f64` split inside the interpolation is the
  C#'s rather than a tidier one;
- sixteen of the seventeen nodes - `ConstantSourceNode`, `GainNode`, `BiquadFilterNode` (all eight
  responses, with its once-per-quantum coefficient recomputation), `StereoPannerNode`, `DelayNode`,
  `IIRFilterNode`, `WaveShaperNode`, `DynamicsCompressorNode`, `AudioBufferSourceNode`,
  `OscillatorNode`, `ConvolverNode`, `AnalyserNode`, `AudioWorkletNode` - which is the one node whose
  work is not ours - `StreamSourceNode`, whose frames come from a decoder on another thread, and the
  routing pair `ChannelSplitterNode` and `ChannelMergerNode`, which are what the port model exists for;
- a C ABI for it in `src/graph_abi.rs`, with nodes named by index rather than by pointer, because a
  graph's node list grows and an index is also what an edge is.

The point of it is `GraphParityTests` in the audio suite: the same graph built on
`OfflineAudioContext` and on the native walk, rendered, compared **sample for sample with no
tolerance**. Sixty-two cases - a constant through a gain, a 128-frame ramp resolved per frame, a
parameter approaching a target exponentially, a parameter ramping geometrically, a ramp cancelled
half way and the same ramp held where it got to, a mono
source in a stereo context, every one of the eight biquad responses, a biquad whose cutoff ramps
across the render, a shelf reading both gain and Q, a splitter and merger routing both halves of
a stereo signal, eight pan and width combinations, a pan driven outside its range, five delay lengths
from none to the line's maximum and a fractional one, a delay time that ramps across the render, a
delay asked for longer than its line, a stereo delay, a five-tap filter with feedback, a filter whose
`a0` is not one, a filter that is a passthrough, five transfer curves including one with an odd middle
entry, a shaper with no curve at all, a shaper given two curves before a boundary, four compressor
curves across both sides of the threshold, four pairs of time constants, a compressor following a
signal that arrives and leaves, a buffer source in four widths and rates, four combinations of start
time and offset, three loop regions, a source read at two rates, every standard waveform from an
oscillator, six combinations of its start and stop, a frequency that ramps across the render, three
detunes, three frequencies with no table to read, a waveform built from Fourier coefficients, a
convolver with one partition, one with three, one with sixteen, one with a stereo response that differs
by channel, one with a mono response against a stereo input, one normalized and one dry, one whose
response is replaced before it renders and one that gives its response up, three window lengths read
oldest first, the same window as bytes, a spectrum at three transform sizes from sixty-four points to
eight thousand, a spectrum read twice under a smoothing constant rather than a default, a byte spectrum
between two decibel bounds, a worklet copying a sine through its own planes, one summing two input
ports, a parameter ramped frame by frame and the same parameter clamped to its declared range, a
processor that throws, a mono stream at the context's rate, a 44.1 kHz stream in a 48 kHz context, a
stereo stream whose right channel is its left's reversal, a stream that runs dry, a seek that plays
silence and then the frame it asked for, four
feedback loops through a delay, and a cycle that nothing can break - and all sixty-two agree
on Windows x64 and macOS arm64. Fifty-five of them agree *exactly*; the five oscillator cases that
produce sound are compared within the cancellation floor described below, which is the only tolerance
this harness has ever needed and the only place the two runtimes disagree, and the two analyser
spectrum cases are compared to within a decibel's last place for a reason the analyser's own section
gives. Every one of them builds
its graph through the command ring, so a mutation that arrived late or out of order would show up as a
wrong sample rather than as a missing node.

That is the harness the port scope says has to exist before any node is ported, and it now
does.

What that harness has taught so far, each of which would have been a wrong number later:

- A first shelf case compared a filter that was being *limited* against one that was not, because
  `AudioDestinationNode` clamps to full scale as it writes the block and the native destination did
  not. The native destination limits the same way now, and a case clips deliberately to pin it down.
- A high-pass settling test failed at 1e-6 after four quanta. The filter was right and the tolerance
  was not: at Q = 1 a 350 Hz high-pass needs about 94 time constants, so it needs 85 ms rather than
  10.7 ms to reject DC.
- The port model's first draft read a node's *output* width to size the destination's block. A
  destination has no output ports, so every sample was silence - which is at least a loud failure.
  The destination is as wide as the device, which is what its `Explicit` mode now says.
- Slicing a port's arena at sixteen planes regardless of the port's width ran off the end for a
  splitter, whose outputs are one plane each. A port's arena is its own width now, which is also what
  makes a splitter's sixteen mono outputs fit in the same budget as one wide one.
- `StereoPannerNode` has two laws, not one, and which applies is decided by the *input* width: a mono
  input is split equal-power by `cos` and `sin` of a quarter turn, while a stereo input folds one
  channel into the other. At hard right with `L = 0.8, R = -0.4` the right channel is `R + L` = **0.4**
  rather than `0.8` - the first expectation I wrote was wrong, not the law. The pan parameter is
  clamped to `[-1, 1]` on both sides, and that case is checked against the managed graph rather than
  against a number I chose.
- A delay line is the first node whose memory cannot be reserved for every slot: a graph of sixty-four
  nodes at three hundred seconds is nearly a terabyte, so the line is allocated by the control thread
  when the node is asked for, owned by the control half, and attached by the registration. Allocating
  it where the node is *materialized* would have been the one allocation the render thread is forbidden.
  A test renders a registration under the allocation probe to keep it that way.
- That line is sixteen channels wide because a delay's width comes from its input, and the first draft
  allocated one channel's worth: a stereo delay then wrote past the end of its own buffer. It passed
  every audio test and corrupted the heap. That is the class of bug the managed allocation had already
  answered - `MaxChannelsPerPort * capacity` - and the answer did not survive the port.
- An `IIRFilterNode`'s coefficients are a list rather than a number, so they cannot ride in a command
  the way a delay's length does. They are copied by the control half and named by the registration, and
  the division by `a0` happens there rather than per sample. Its one interesting behaviour is not the
  difference equation but the guard around it: a filter whose output stops being finite silences itself,
  clears its history and says so once, because an infinity in a graph is a graph that has stopped making
  sound with no other symptom. A native graph has no diagnostic channel, so it counts (`iir_faults`) and
  a caller can ask.
- A wave shaper's curve is the first payload a caller may *replace* while the graph runs, which a
  construction-time argument cannot express. It travels in a box that is owned by exactly one thread at
  a time: the control half fills one and enqueues a command naming its slot, the render half takes that
  box and puts the one it was holding back. The slots are indexed by the command's ordinal, so a
  command and its box are the same slot and the same number, and `consumed` is what tells the control
  half when a box has come back. Two boxes are in flight at any moment and they trade places, so a
  curve set every quantum allocates nothing after the second. A test asserts that under the probe.
- One transcription detail cost a one-ULP parity failure: the managed shaper adds the one before the
  position in `f32` and takes the difference between two curve entries in `f32` as well, widening only
  where the expression's types say so. Writing either of those in `f64` moved the last place of some
  samples - which is the sort of thing only a zero-tolerance harness can find.
- The compressor is the one node whose arithmetic is ours rather than the specification's, so the port
  had to reproduce a library's choices and not merely a sensible compressor. Two of them were invisible
  until compared: its gain state starts at **one decibel**, not at unity, so its first frames are a
  slight boost before the first update pulls the gain towards its target; and its ratio slope is
  computed in `f32` and only then widened, because `Math.Max(1, ratio)` binds to the `float` overload.
  The second one showed up as a one-ULP difference on the first unclamped sample and nowhere else -
  every earlier frame had been clamped at full scale and so agreed by accident.
- That investigation is worth recording for the next port: the managed side's `Math.Exp`, `Math.Pow`
  and `Math.Log10` and this crate's `exp`, `powf` and `log10` produce bit-identical results on the same
  machine, checked by printing both. .NET's transcendental functions are therefore *not* the source of
  a last-place disagreement here, and an ULP mismatch should be looked for in the arithmetic around
  them first - which is where this one was.
- A buffer source is the first node with no input and a clock: `Start` and `Stop` carry *times*, so
  the node waits, begins mid-quantum on the frame its start time names, and stops on the frame its stop
  time names. Its buffer arrives with it, planar and at its own rate, which the node resamples to the
  context - the width of the node comes from the buffer, because a source has no input to take a width
  from, and a source that got that wrong would play a stereo clip out of one plane and into both
  speakers.
- Two details worth knowing about that node's shape. A loop whose region begins *after* where the
  source begins clamps the read position into the region rather than playing up to it, so the first
  frames all read the region's start - that is the managed `Wrap`, and it is a quirk rather than a
  design, pinned by a test rather than tidied away. And the managed node reports "ended" through an
  event raised after the walk; a native graph has no application callback in the render region, so it
  counts (`ended`) and a caller polls, which is a deliberate divergence rather than an oversight.

- A source that was never started is silent, and that includes the constant: the managed
  `ConstantSourceNode` returns from its processor before it writes until `Start()` has been called, so
  the crate's constant arm is gated on the same `started`/`finished`/`start_time`/`stop_time` flags the
  oscillator's is. This is the one place the port's own tests had to learn something: forty-two of them
  built a constant straight into a gain and rendered it, which had silently relied on an ungated arm, so
  they now start their source the way an application does. The parity harness does the same, in
  `AddStartedConstant`, because the walked side it compares against always calls `Start()`.

## The renderer seam

An application does not talk to a graph; it talks to a context, and a context talks to a renderer. That
is the whole of the seam: `IAudioGraphRenderer` is twenty-one members, and everything a graph asks of the
thing that turns it into sound is one of them - a block to fill, a queue to drain, the configuration of
a node, the two transports a source has, the settings that have no timeline, and the note that
something ended.

Two implementations satisfy it. `GraphRenderer` walks the managed processors, which is what the
library has always done, and `NativeGraphRenderer` builds the same nodes in this crate and renders one
quantum at a time into the block the driver handed it. A context chooses with the `AppContext` switch
`Kolvir.Feature.Audio.NativeRenderer`, or the environment variable `KOLVIR_AUDIO_NATIVE=1`, so the
switch is not yet the default and the application-facing API is identical either way - which is the
whole point of doing it in this order, because a parity case can hold both sides to the same samples
while the managed side is still there to be the reference.

- **Construction is on the application's thread, and it is synchronous.** The ring is single-producer,
  so a node is added by `INativeNodeBuilder.Add` as the node's core is built rather than by a command
  the render thread would have to apply. That is why there is no `Register` command in the ring at all:
  the node exists before the first command that names it can be queued.
- **Automation does not cross the ring.** A parameter holds its timeline and forwards the same clamped
  values to a sink bound to its slot and index when the node is built - so an application that
  scheduled automation before the node existed would be scheduling on the managed side only, which is
  why the sink is attached at construction and not later.
- **What has no timeline crosses the seam instead of the sink.** An oscillator's waveform, a filter's
  response, a shaper's curve and a waveform given as Fourier coefficients are things a node can be told
  after it was built, and none of them is scheduled: there is nothing to ramp and no time to put on
  them. They are four more renderer members, and the managed walk answers all four by doing nothing
  because its processor was handed the change already. This is a real class of bug rather than a
  formality - the demo's own chain sets its oscillator to `Sawtooth` in an object initializer, and
  before these existed the walked graph played a sawtooth while the native one played the sine it was
  constructed with.
- **The demo's chain renders natively.** A sawtooth through a lowpass and a gain into an analyser, with
  a feedback loop through a quarter-second delay, comes out sample for sample the same on both sides
  over a block long enough for the echo to come back - which is the first thing in this port that was
  measured on a graph somebody would actually build rather than a pair of nodes.
- **A slot goes back when its node does.** A node is a claim on a slot for as long as it renders, so
  the crate has a retirement: the node leaves the walk, every edge to or from it goes with it, and the
  slot is the next one a registration gets. That is what makes a voice possible in a native graph at
  all - one stream source per playback - and without it a graph would work correctly until it had made
  as many nodes as it had slots and then stop, which is the kind of leak that no amount of correct
  arithmetic hides. The edges are removed by the scan that has to happen anyway, because the ones that
  leave a node live on the nodes they arrive at rather than on the node itself.
- **Fourteen of the seventeen nodes can be built natively.** The sources, the filters, the routing
  nodes, the shaper, the compressor, the analyser, the buffer source and the convolver - every kind
  whose construction is not a ring its caller fills. The stream source is the one left, and it is left
  because it is not a description problem: its feeder in C# writes into its own ring, and moving that
  feeder onto this crate's ring is a port of its own. The worklet has no native node at all. A context
  with a native renderer therefore *refuses* an undescribed node at construction rather than rendering
  it as silence, which is the behaviour the switchover has to keep - a muted voice is the one failure
  nobody reports.
- **An end is a note the slot holds.** The managed source raises its `Ended` event from its processor,
  which is application code running inside the walk; a native graph has nowhere to run it, so the walk
  leaves a flag on the node and the renderer collects it after the quantum, once, and raises the event
  outside the render region. That closes the last member of the seam: `MarkEnded` is what the renderer
  says, and `kolvir_node_take_ended` is what it asks.
- **The switch is still a switch, and that is now the only thing left.** What keeps the default where it
  is is the stream source: every clip an application plays goes through it, so a context that rendered
  natively by default would refuse to build a voice. Flipping it is one line in `CreateRenderer` and the
  line is deliberately still there.

## The wavetable bank

An oscillator reads one cycle of its waveform from a table and interpolates, so a table that differs in
its last place is a different sample. The tables are band-limited - one per octave, each built from only
the harmonics that fit below the band's Nyquist - and they are built by walking a rotating phasor round
a cycle, renormalised every sixty-four samples so rounding cannot accumulate into an amplitude the
harmonic never had.

That is `src/wavetable.rs`, and it was ported *before* the oscillator rather than with it, because it
asks the one question worth asking early: do the two runtimes' `sin`, `cos`, `sqrt`, `log2` and `pow`
agree? Every sample of every table of all four waveforms at three sample rates is identical, the band a
frequency selects matches over the whole range, and so does the interpolation between two samples at an
arbitrary phase - with one exception, and it is the interesting one.

Where a table *cancels* - the middle of a square wave, the end of a sawtooth - the residual is the
accumulated last-place error of hundreds of terms, and on arm64 macOS .NET's `Math.Sin` and `Math.Cos`
differ from the platform libm's in the last place for arguments in the thousands of radians. A square
wave's zero crossing is then `4.11e-14` on one side and `4.07e-14` on the other: 270 dB below full
scale, and the only place the two disagree. On Windows they agree exactly. The comparison is therefore
exact everywhere except within 1e-9 of zero, where it is that wide - which keeps the harness able to
say "the port is wrong" without saying it about two libms disagreeing about almost nothing.

So an oscillator built on these tables will read the same numbers rather than merely make the same
sound.

## The oscillator

With the tables measured, the node itself is small: a phase accumulator that asks the table for the
band its frequency falls in, reads it at the phase it has reached, and advances by
`frequency / rate`. Two a-rate parameters, `frequency` at 440 by default and `detune` in cents; the
same clock a buffer source has, so it begins and stops on the exact frame its times name.

Everything interesting about it is in the two things it does *not* do:

- **A frequency with no table is silence, and the phase holds.** Zero, a negative frequency, or
  anything at or above Nyquist has no band, and the node reads nothing - but it also does not spend the
  phase it would have advanced through, so a tone that stops sounding and comes back is where it left
  off rather than a quantum further round its cycle. That is one `continue` and it is the difference
  between a muted oscillator and a detuned one.
- **A change of waveform keeps the phase.** A type change hands the node a different bank rather than
  editing the one it is reading: the tables are immutable, so the control half can build the new one
  and the render half can swap a pointer without either of them writing memory the other is reading.
  The old bank is not freed while the graph lives - for the same reason a delay's line is not - which
  costs ninety kilobytes a waveform and removes the question of when it is safe to drop one.

The banks are per graph rather than per node, and the four standard waveforms are built once each and
shared, exactly as the managed `WaveTableBank.ForBuiltIn` shares them: a second square oscillator costs
nothing. A custom waveform is Fourier coefficients, which travel through the control half the way an
IIR filter's coefficients do, because a list cannot ride in a command and building eleven tables on the
render thread is not a thing a render thread may do.

One divergence, and it is the same one the buffer source has: the managed node raises `Ended` when its
stop time arrives; the native node counts it. But the *reason* differs, and it is worth saying: a
buffer source ends twice over - by running out and by being stopped - while an oscillator has no end of
its own to run into, so its stop is the only end there is. A test pins that the count is one, and that
it is not incremented again on every later quantum.

## The transform

The convolver needs a transform every quantum in both directions and the analyser needs one whenever
somebody reads a meter, and a second transform is a second thing to get wrong. So `src/fft.rs` is
`Fft` transcribed, and like the wavetable bank it was ported before the nodes that need it: the
interesting question is whether two runtimes build the same twiddles, and it is cheaper to answer that
than to debug it later through a convolution.

It is radix-2, iterative rather than recursive because it runs on the render thread, and it allocates
nothing after construction - the bit-reversal order and the twiddles are computed once for the size it
was built with. A span shorter than the transform is refused rather than padded, because a caller with
fewer samples than points has a bug and filling the rest with zeroes would hide it; a span *longer*
than the transform is transformed in its first points, which is what lets the convolver keep both
halves of a real signal in one buffer.

Every size from 2 to 4096, forwards and inverts identically on both sides, bin for bin, with **no
tolerance at all** - and the round trip too, which is the same loop with a sign and a scale swapped and
so the part a forward-only test would miss. That is worth contrasting with the wavetable bank: a
twiddle's argument is `-2*pi*i/size`, which lies within one turn of zero, and in that range the two
runtimes' `cos` and `sin` agree exactly. The bank could not say that, because a phasor's step for a high
harmonic is an argument in the thousands of radians, and there they do not. Same two functions, opposite
answers, decided entirely by how far round the circle the argument has been.

## The convolver

The transform measured above has its first user: uniform partitioned convolution, partitioned at the
render quantum. The response is cut into 128-frame pieces, each transformed once as it arrives; every
quantum the incoming block is transformed once, multiplied into every partition, and each product is
inverted and **added into a tail line at that partition's own offset**. That last word is the whole
design: a partition's contribution starts at `partition * 128` rather than at the transform boundary it
was framed on, which is what makes the node's own latency zero - the output for block `n` uses the
transform of block `n` immediately - and it is why the tail line is a sliding sum rather than a queue
of finished blocks.

The memory is the control half's, like a delay's line: ten seconds at 48 kHz is 3,750 partitions and
about eight megabytes of spectra, which no graph can reserve for every slot and no render thread may
allocate. The node holds a pointer to it. The one thing that differs from every other payload is that
*the walk writes into it* - the tail line is the node's running sum, shifted one block per quantum -
so the tail alone sits behind an `UnsafeCell` and the spectra beside it do not need one.

Four things the tests taught, three of which were my arithmetic rather than the node's:

- **A response that has run out does not leave exact silence.** A block multiplied by a delta's
  spectrum and inverted comes back as the delayed block *plus* about `7e-9` of rounding where the
  zeroes should be, so a convolution with a single tap at three frames leaves a residue of that size for
  the two quanta it takes the tail line to empty. My first test asserted exact zeroes at frame 131 and
  was wrong. The test now says both halves of the truth: below `1e-6` while the residue passes, and
  exactly zero once the line has emptied - which it does, because a zero block's transform is exactly
  zero and adds nothing new.
- Unit-energy normalization of a one-tap response of two is **the identity**, not half the signal:
  the energy is four, so the gain is a half, and a tap of two times a half is a tap of one. I had
  written the expectation as half the signal, which is what a tap of *one* would give after a gain of a
  half.
- A stereo response is two planes of `frames`, not one plane of `2 * frames`; the first version of that
  test passed a mono array as a stereo buffer and the constructor refused it.
- The output outlives the input by the response's own length, so "silence starts where the input stops"
  is off by the last tap's position.

And the one that is a decision rather than an arithmetic slip: a response longer than ten seconds is
**refused**, not allocated. The specification sets no limit at all; accepting an hour-long file and
failing on the allocation would be a worse answer than saying no, and the refusal is the managed node's
own limit rather than one invented here.

Replacing a response while the graph runs, and giving one up, both work: the impulse travels in the
same mailbox the wave shaper's curve does, which is now `Mailbox<T>` rather than a curve's own - a box
with one owner at a time, slots indexed by the command's ordinal, `consumed` telling the control half
when a slot is its own again. The two payloads differ only in what happens to a box that comes back: a
curve's is refilled, and a response's is eight megabytes of spectra that are *dropped*, on the control
thread, where a free is a thing that may happen.

That last sentence is now an assertion rather than a comment. The allocation probe counted allocations
and no frees, so "the render thread does not free" was a promise nobody could fail; it counts both now,
and a test renders an impulse swap under it and requires zero of each. It is a different question from
the one the other tests ask - a dropped box leaks nothing and produces no wrong sample - so nothing else
in the harness would have caught it.

## The analyser

The first node whose state is read by a thread that is not the render thread, and the first whose work
is done when somebody asks rather than when the audio arrives. It passes its input through unchanged -
a meter that coloured the sound would be a bug in the meter - and keeps a mono copy of the most recent
frames in a ring: summed and divided by the channel count, because a meter shows one waveform and not
one per speaker. The spectrum is computed by the thread that reads the meter, which is what keeps a
344-per-second transform off the render thread and out of quanta nobody is looking at.

Three lifetimes live in one struct, each separated by what protects it:

- **The ring** is written by the walk and read by a caller, one `f32` at a time. Nothing guards it,
  because reading a slot that is being written is what the specification permits a read to do.
- **The write index** is an atomic, published at the end of every quantum. The managed node advances it
  per frame, so a reader there can see a quantum half-written; this **narrows that window deliberately**
  - a reader sees a whole quantum or none of it - and it is a divergence to know about rather than one
  to fix.
- **The spectrum** is published by the control thread through an atomic pointer, and no spectrum is
  ever freed while the graph lives: a change of size pushes the old one onto a `retired` list. A reader
  that has loaded a pointer therefore reads settled memory rather than racing a reallocation, which
  costs a few kilobytes a size change and buys the only property that matters here.

That is a different arrangement from the delay line's, which is the control half's whole and written by
nobody else, and from the convolver's, whose tail is the walk's alone. This is the first place where
the two halves both write and a third thread reads.

What the tests taught, and the first two are worth recording because the *node* was right and my
expectations were not:

- **A time-domain read is oldest first.** `GetFloatTimeDomainData` fills `destination[i]` from
  `At(size - 1 - i)`, so index zero is the oldest frame of the window and the last is the newest - the
  order a waveform is drawn in. I had written three assertions on "newest first" and the node disagreed
  with all of them.
- **The window is the most recent frames**, not the end of whatever quantum was last rendered. A test
  that put its interesting samples at the start of a thirty-two-frame buffer read a window of silence,
  because the window sits at the *end* of the quantum.
- A stereo pair chosen as `left` and `0.5 - left` has an average that is a constant, so the channel
  test could not have failed. It compares a ramp against its own reversal now, and asserts the average
  varies.
- **A decibel's last place belongs to the libm.** The same bin of the same sine reads -1.5294925 on one
  side and -1.5294924 on the other: the transform underneath agrees exactly - the "every size" cases
  above say so - and the two `log10` implementations do not. So `SampleParity.AssertSameDecibels`
  allows one ulp of the result and nothing more, which is a statement about a reading rather than about
  the sound.

A byte time-domain read is the same frames scaled by 128 and 127 and clamped - so an overdriven input
reads as full rather than wrapping - and a byte frequency read maps the two decibel bounds onto zero and
255, truncating, so a bin may land one byte either side of a boundary. Changing the size gives the node a
new transform over the ring it already has, which is what makes a size change a change of the meter
rather than of the sound, and a read is not a command: a meter that waited for a quantum boundary would
be showing the sound of a millisecond ago.

## The worklet

The one node whose work is not ours, and therefore the one place the walk calls code it did not write.
`kolvir_graph_add_worklet` takes three things: a function pointer, an opaque state, and the descriptors
of the parameters the caller's processor declared. Every quantum the walk resolves those parameters,
mixes the inputs and then **calls that function with a pointer to one quantum** - `frames`, the sample
rate, the port counts, a pointer per plane, a channel count per port, a pointer per parameter's values,
and the state handed back untouched.

Nothing is copied in either direction. The plane pointers name the node's own arena, which is already
laid out port-major and channel-minor with sixteen planes per port - the layout a managed
`AudioQuantum` indexes - so a worklet that passes its input through costs one call and no memory. The
managed side is what makes that worth anything: `NativeWorklet` turns the same pointer into the same
`AudioQuantum` a managed node would have been given, so a processor written against the managed graph
runs here unchanged. That is the whole of the "worklets excepted" in the port's scope.

Three things had to move to make room, and each is worth knowing where it settled:

- **The arena.** A node's planes exist from construction because the render thread may not allocate,
  and they used to be exactly two full ports - one in, one out. A worklet's ports are all as wide as a
  port can be, so two in and two out is four ports, and `MAX_PORT_PLANES` doubled to 64. That is a
  megabyte more at the default capacity for every graph, and it buys a sidechain or a crossfade.
  A registration whose ports do not fit is **refused at the call** rather than in the walk, because a
  node that wrote past its own planes is not a state to recover from.
- **The parameters.** `MAX_PARAMS_PER_NODE` was five, because that is a compressor's threshold, knee,
  ratio, attack and release. A worklet declares its own, so the bound is the port's now, at sixteen -
  and a processor that declares seventeen is refused rather than truncated.
- **The parameter planes.** A worklet's `AudioParam` is a *view*: the values are resolved by the walk,
  and the managed side attaches each plane on the first call, once, because a node's array is a field
  of the node and does not move. `QuantumValues` inside `Process` is the render thread's own
  resolution - which is what makes a ramp sample-accurate across the boundary. Scheduling is the
  graph's, by index, because a native node has no names.

The containment is the C# half's and it has to be: an exception crossing an `[UnmanagedCallersOnly]`
frame tears the process down, so the trampoline catches, latches, and stops entering the CLR - which
leaves a node that writes nothing, which is silence. Both sides report it; the native one reports the
exception itself rather than a string about it.

Two divergences, both found by the parity cases rather than by reasoning:

- **A quantum whose parameter does not move is not fully written on the managed side.** `FillQuantum`
  notices that the parameter is constant, writes `_values[0]`, and stops - so a processor that copies
  the whole `QuantumValues` plane sees the *previous* quantum's frames after the first. The crate fills
  all 128. The parity case ramps across the entire render rather than across one quantum, so no quantum
  is constant and the comparison is of the thing that matters; a crate test pins the k-rate behaviour
  separately, which is the same quirk with a descriptor behind it.
- **`Enqueue` is not ported.** The managed node's command carries a delegate, and a native command
  carries numbers, so a worklet's out-of-band work has no path across yet. Everything continuously
  valued belongs on a parameter anyway, and that path works.

## The stream source

The one node whose samples do not exist when the graph is built. Everything else here either computes
its sound or is handed a buffer at construction; a stream is fed while it plays, from a decoder that is
somewhere else, and the two threads that meet over it are why the node is more synchronisation than
arithmetic.

The seam is deliberate and it is the shape the port's scope asked for: **the decoder stays in C#**. What
a codec is, is not the render thread's business, and decoding is not a job that could run there without
allocating. So `src/graph/stream.rs` owns the ring and the walk owns the read, while `StreamSourceNode`
keeps calling its `IAudioStreamDecoder` on the feeder thread and hands the frames across through the
ABI. `kolvir_graph_add_stream_source` builds a node with no input, one output as wide as the caller
asked, and a ring; the caller writes frames and reads counters, and the node's own code is a masked read
plus the resampler a buffer source already uses.

The ring is the managed one, because it has to be - it is what makes a 44.1 kHz decode sound like a
44.1 kHz buffer:

- **Frames are numbered absolutely**, not by index: a frame's number is how many have ever been written
  before it, and the index inside the storage is that number masked to the capacity. A wrap therefore
  costs nothing to compute, a seek is a renumbering rather than a copy, and the walk can name its
  position with a plain frame number.
- **Capacity is `max(2048, source_rate / 2)` frames** - half a second of input, at least two blocks -
  which is the managed sizing to the frame, rounded up to a power of two so the mask works.
- **One producer, one consumer, no waiting.** The write count is published after the samples it covers,
  so a reader sees a whole frame or none of it. A caller never blocks and the walk never waits: a
  stream that runs dry plays the frames it has, leaves the rest of the quantum silent, and counts it.

Everything the render thread cannot do for itself is a handshake, and each of the four is a pair:

- **The transport** - `start`, `stop`, `resume`, `set_paused`, `set_loop` - is atomics the walk reads.
  Stopping is not ending and raises nothing, which is the managed node's rule too.
- **A seek is two halves.** The walk cannot move a decoder, so `kolvir_node_stream_seek` only asks, and
  the walk plays silence until the caller reports what it did with `kolvir_node_stream_finish_seek`,
  renumbering the ring to the frame that was asked for. Getting those two the wrong way round renumbers
  the ring behind frames that are already in it, which the seek parity case pins.
- **A wrap is the caller's too.** `kolvir_node_stream_wants_wrap` says the whole pass has been fed and
  `kolvir_node_stream_wrapped` says it has been wrapped, because only the caller knows whether it had
  room to refill behind the tail - and a wrap with no room is the gap the wrap exists to remove.
- **The end of the input is declared**, not inferred: `kolvir_node_stream_mark_input_ended`. An empty
  ring is a starve, because a decoder that is one moment behind and a decoder that has finished look
  identical from the render thread.

That last pair is the finding this slice earned. The parity case for a stream that runs dry compared the
same two renders, agreed on every sample, and disagreed on a counter - one underrun against seven. The
walk was right and the test's feeder was incomplete: without the caller declaring the end, the silence
after the tail is starving one quantum at a time, and with it the pass has simply finished. The
distinction is not cosmetic; it is the difference between a buffer that will fill and a stream that has
ended, and it is the caller's obligation on both sides.

One smaller finding, from wiring it up: `kolvir_node_stream_write` answers with **how many frames it
took**, not with a status, which is a shape an ABI should use sparingly - the first native caller read a
successful 1024 as a failure. It stays, because a partial write is a real outcome when the ring is
nearly full, and the managed wrapper now says so.

## Cycles

A cycle is legal only through a `DelayNode`, and the walk needed nothing new for it: the DFS already
marks a node before descending, so the node that closes a loop is simply never revisited - whichever
node of the loop the walk reaches first is emitted first, and it reads the other's output plane from
the quantum before. That is the delay's "128 frames whatever `DelayTime` says", and it is a property of
the ordering rather than of the delay.

What was missing was the refusal. A loop with nothing in it that supplies latency has no reading to do,
so the managed graph throws when the edge is connected. The native check runs where the topology lives,
at the boundary that applies the edge, and counts the refusal instead - because the topology is the
render half's and a control half that kept a copy would be a second source of truth to keep in step.
The app-facing layer keeps its own edges and can still throw before the command is ever enqueued; the
native refusal is the backstop underneath it. That is a difference a caller can see today, and a parity
case pins both halves of it: the loop renders identically, and the illegal one is refused on both sides,
one by an exception and one by a counter.

One node is not here, and it is not a gap: `AudioDestinationNode`. The walk has a destination already -
slot zero, the block's own interleaved output, limited to full scale as it writes, which is what the
golden side does at the same place - so there is nothing for a node to hold.

A gap that this list used to carry and that turned out not to exist: a node with two inputs of
*different* widths. The only multi-input node in this graph is the merger, and its inputs are each
fixed to one channel - so a stereo source arriving at one of them is down-mixed by the mixer that
already exists, and nothing needs a per-input width the port model does not have.

## The command ring

Slice S0 left the graph mutable only from the side that renders it, which is safe in a test and not in
an application: a UI thread adding an edge while the render thread walked was a race. The queue is
ported now, and the two halves of a graph are separate allocations:

- `Control` is the application thread's half - the queue, the slot counter, and nothing else. Every
  entry point that changes a graph takes one, and a pointer to it is what `kolvir_graph_control` hands
  out.
- The graph is the render thread's half: the slots, the planes, the walk, the block.
- They do not overlap, so `&Control` on one thread and `&mut Graph` on the other are references to
  disjoint memory rather than a data race the type system could not see. That is the whole reason the
  control half is a pointer into its own box.

The rules are the managed ring's, because the reason for them is the render thread's deadline: fixed
size, single producer, single consumer, at most 64 commands applied per quantum so a caller in a loop
cannot starve the walk, and **drops rather than blocks** when full. A command is counted twice over -
dropped when the queue had no room, refused when the render thread could not apply it - and both counts
are on the ABI, because a dropped topology command is a missing edge.

Three things are the port's rather than the C#'s, and all three are about not allocating on the render
thread:

- **Every slot is allocated at construction.** A node arriving at a boundary is a kind stamped into
  memory that already exists, because materializing one would allocate its planes. A graph therefore
  costs its full node capacity up front - about 128 KB of planes for 64 nodes at two channels - and an
  edge is a push into capacity its node reserved when it was built.
- **An assignment is a command, not a write.** `AudioParam.Value` moves the intrinsic and schedules a
  step where the graph is, which the render thread applies at the boundary it sees it.
- **A timeline is a fixed array.** `compact_for_step_at` drops the events a step supersedes, which is
  what keeps a dragged slider from filling a parameter: sixty assignments a second would exhaust a
  bounded timeline in a second otherwise, and the managed implementation fills its array until it
  reaches its 4096th event and throws.

The evidence that it works is `CommandRingTests`: a change waits for a boundary, a command naming a
node that does not exist is refused rather than guessed at, a full queue drops exactly what it cannot
hold, and - the one that matters - an application thread assigns 20,000 times while the render thread
renders, and every frame is still a number a gain in [0, 1] could produce.

## What keeps it honest

- `rust-toolchain.toml` pins the toolchain, and the test workflow reads the channel out of that file
  rather than restating it, so cargo and the pinned channel cannot disagree.
- The crate's own suite runs on all three CI legs (`cargo test --release --locked`), because the
  struct sizes it pins by hand are a promise about that leg's pointer width.
- `kolvir_audio.h` is generated from `src/lib.rs` and checked in, so one leg regenerates it with a
  pinned cbindgen and diffs - drift between the header and the code fails the build instead of
  surfacing as a wrong number in a worklet.

## Not done

This is an exploration branch. What is genuinely outstanding:

- **The `cpal` device sink has not been exercised against hardware.** It links on all six RIDs the
  package ships, so this is about latency reporting and callback sizing rather than about whether the
  artifact builds. Everything else in this library is driven by the managed tests through the null
  sink.
- **The default renderer has not moved to this one.** `NativeGraphRenderer` is a second
  `IAudioGraphRenderer` that renders every node the graph has, chosen by
  `Kolvir.Feature.Audio.NativeRenderer` or `KOLVIR_AUDIO_NATIVE=1`; an application that asks for
  neither still walks the graph in managed code. See "The renderer seam" above for what is left, and
  `dev-docs/NATIVE-PACKAGING-PLAN.md` for the delivery that has to be in place before the default can
  move: a RID the package does not carry has no library to load, and that has to degrade rather than
  fail.
- **The managed binding's shape is a prototype's.** `KolvirAudioEngine`, `KolvirAudioGraph` and the
  worklet path were the first C# over this ABI; the shipped seam is `NativeGraphRenderer` and the
  managed `AudioProcessor` / `AudioWorkletNode` surface over it, which is what the tests and the demo
  drive.
