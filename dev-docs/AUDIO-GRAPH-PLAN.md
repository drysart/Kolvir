# The audio graph plan

Status: **plan only. Nothing described here is built.** This document proposes an API shaped
like the JavaScript Web Audio API inside `Kolvir.Feature.Audio`, and the port of the existing
clip playback onto it so that the assembly has one implementation of playing a sound instead of
two.

It is a plan and not a specification. [AUDIO.md](AUDIO.md) is the specification of what the
package does today, and it changes only when the behaviour changes - so this change adds one
document and touches nothing else. Everything in `AUDIO.md` that the port changes is listed in
D22, in the form it would be rewritten to, so the edit lands with the code that earns it rather
than before it.

Paths below are relative to `src/features/Kolvir.Feature.Audio/` unless they say otherwise.
`common/`, `windows/`, `macos/` and `linux/` are the four folders of
[FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) section 4, and the rule that governs every
decision here is in that section: a feature takes the lowest rung it can reach, and `AUDIO.md`
section 1 says this package is rung 3. Nothing in this plan changes the rung, the package, or
the layout.

## What the feature is for

Today the package plays a *clip*: a whole decoded sound handed to a device, which plays it. What
it cannot do is build a sound out of parts - an oscillator through a filter, a recorded buffer
through a reverb, a mix whose balance is changed while it runs - because the only thing it can
say to a device is "here is a buffer, play it".

The API is the JavaScript Web Audio API's, in its own vocabulary and in C#'s spelling, and the
split between the two is a rule rather than a habit.

**The vocabulary is Web Audio's.** `AudioContext`, `IAudioNode`, `AudioParam`,
`AudioWorkletNode`, `BiquadFilterNode`, render quantum, tail time, a-rate and k-rate, and the
schedule vocabulary of `SetValueAtTime`. That is a deliberate choice of someone else's design
over one of ours, for three reasons. The shape is documented to the level of individual
coefficient formulas, so "the same graph renders the same samples" is a claim a test can hold
rather than a matter of taste. Naming it differently in 2026 would buy nothing and cost a reader
the ability to use the MDN page they already know. And its semantics are specified in terms of a
fixed render quantum and a graph of nodes, which is a design that survives contact with three
very different native APIs - which is the part this package actually has to get right.

**The spelling is C#'s**, because this is a C# library and an API that fights its own language is
not one anybody should have to call:

- Interfaces take the `I` prefix: `IAudioNode`, `IPlatformSink`. `IAudioNode` is the spec's
  `AudioNode` with that rule applied, and it is the name this feature was asked for.
- Types, methods, properties and events are `PascalCase`: `Connect`, `Disconnect`,
  `SetValueAtTime`, `LinearRampToValueAtTime`, `CurrentTime`, `SampleRate`.
- Parameters and locals are `camelCase`, so `Start(when, offset, duration)` and
  `OpenSink(device, sampleRate, channels)` are right and a reader who "fixes" them is wrong.
- Events follow this library's `AddXHandler` convention rather than the browser's `on*` property:
  a `Voice` has `AddFinishedHandler` and an `AudioBufferSourceNode` raises `Ended`.

**A browser member is quoted in the browser's spelling, and a member of ours is written in**
**C#'s.** `getChannelData()` and `connect()` are correct when describing what the specification
does; `GetChannelData(int)` and `Connect` are correct when naming what we ship. That distinction
is what keeps a document honest as it ages, and the reason this one has no `connect` in it.

Three facts shape every decision below.

**The first is the direction of the data.** Web Audio is *pull*-based: the graph renders a fixed
128-frame quantum at the context's own sample rate, on an audio thread, and the destination asks
for blocks. The package today is *push*-based: a clip is handed to a platform stream and the
platform does the rest. So the central problem is a new seam for a continuous stream, and the
answer adopted here (D4) is the one the Linux half already demonstrates - the graph renders a
block on a thread we own and then blocks writing it into the sink.

**The second is that there is one implementation of playback, not two.** The existing clip API
is not preserved alongside the graph; it is re-implemented on it (D2). A beep and a graph are
the same machinery with a different amount of it switched on. That is what makes the
per-platform voice seam deletable (D3), and deleting it is the largest single benefit in this
plan.

**The third is that the realtime contract is the feature, not a caveat on it.** A node's
`Process` runs on the render thread under a rule that no ordinary C# obeys by accident: no
allocation, no lock, no blocking, no UI-thread call, no escaping exception (D18). Everywhere the
plan looks over-engineered, it is that rule being taken seriously.

## Where the feature stands today

Verified by reading the code, because the decisions below turn on what is actually there rather
than what it looks like from the documentation.

- `AudioClip` is immutable decoded audio: 16-bit signed PCM, interleaved, at the clip's own rate
  and channel count. `WavAudioClipReader` normalises 8-, 24- and 32-bit integer and 32-bit float
  files to that one format at load.
- `IPlatformAudio` is `Enumerate()` and `Open(device, clip, volume, loop)`, returning
  `IPlatformVoice` - `Start`, `Pause`, `Resume`, `Stop`, `SetVolume`, and an `Ended` event. It
  is internal, and `InternalsVisibleTo("Kolvir.Feature.Audio.Tests")` is what lets the suite
  drive it.
- **One voice is one stream.** The platform mixes and resamples for us - XAudio2, CoreAudio, and
  the PulseAudio server - so the package has never mixed anything.
- `IAudioEngine` is `Devices`, `DefaultDevice`, `Path`, `Refresh()` and `Load(Stream)`.
  `Devices` is never empty and `DefaultDevice` is never null, both kept by a null device at the
  end of the list.
- Windows is one XAudio2 engine and one mastering voice **per voice**, a source voice, one
  `SubmitSourceBuffer` for the whole clip, `LoopCount = 255` for native looping, and
  `BufferEnd`/`StreamEnd`/`VoiceError` reporting the end.
- macOS is one `AudioQueue` per voice with the whole clip in one `AudioQueueBuffer`, and looping
  is a re-enqueue from the buffer-completed callback.
- Linux is `pa_simple`, one stream per voice, with a dedicated writer thread that blocks in
  `pa_simple_write`. That half is already a pull-shaped loop paced by the sink - it is the model
  D4 generalises, and it is why the plan is not inventing a shape so much as promoting an
  existing one.
- The null device is not a platform. `AudioEngine.Start` branches on `Target.IsNull` and builds
  a `Voice` with no platform voice and a shared `NullTimeline`, which is one `Timer` from this
  library re-aimed at the nearest deadline, created on the first silent voice rather than at
  startup.

Four corrections to the briefing that preceded this document, recorded because a plan built on a
mistake is worse than one that says so.

- **`AudioClip` is not wholly immutable.** Its samples are; the object also holds the
  `AudioEngine` that created it and dispatches `Play`/`Start` through it. Immaterial to the
  design, but "immutable" is a stronger word than the type deserves.
- **`Ended` is not "posted to the UI thread by the engine".** `IPlatformVoice` raises it on a
  platform thread; `Voice.End` performs the **state transition synchronously on that thread**
  and posts only the *handler* through `Application.BeginInvoke`; with no `Application` the
  handler runs inline. The distinction matters because the plan's threading rules are about who
  may touch what, and today a platform thread does transition state.
- **There is no null platform.** The null device is a branch in `AudioEngine.Start`, not an
  implementation of the seam. This plan turns it into an implementation (D3, D4), which is what
  lets it answer "the platform half has no sink yet" as well as "the machine has no sound".
- **`AudioClip.Samples` is `internal`.** A graph node in the same assembly reads it without any
  public API change, which is why `AudioBuffer` (D15) is an addition rather than surgery on the
  clip.

## What the port changes

The single argument for moving the existing API onto the graph is that **a voice is a large
platform surface and a sink is a small one.** Today three native halves each implement six
behaviours - loop, pause, resume, volume, per-voice stream lifetime, and end detection - and
each does it with a different native mechanism, so the behaviours are tested by hand three times
if they are tested at all. A sink implements two: write a block, blocking until there is room.
Everything a voice did above that becomes portable code with one implementation.

| | Today | After the port |
|---|---|---|
| Windows | one `IXAudio2` engine, one mastering voice and one source voice **per voice**; native loop; `Stop`/`Start` for pause; `Volume` on the source voice; `BufferEnd`/`StreamEnd` for the end | one engine, one mastering voice, one source voice and a ring of three submitted buffers **per context**; the sink reports the end of the buffer it was given, and nothing else |
| macOS | one `AudioQueue` and one `AudioQueueBuffer` holding the whole clip **per voice**; loop by re-enqueue | one queue with a ring of buffers **per context**; the free list is the only state |
| Linux | one `pa_simple` stream and one writer thread **per voice**, with block scaling for volume, a `_resumed` gate for pause and a flush for stop | one `pa_stream` **per context**, fed when the server reports room, with our thread driving the mainloop |
| `common/` | `NullTimeline` with deadlines, rearm and loop accounting; `Voice` branching on null-or-platform; `AudioEngine.Start` forking | one code path; `Voice` is a thin owner of a source node and a gain node (D2) |

What is deleted, named rather than summarised:

- **`IPlatformVoice` and `IPlatformAudio.Open`,** and with them every per-voice stream in all
  three halves: `XAudio2Voice.Open`'s whole construction, its native looping, its pause and
  volume; the `AudioQueueVoice` clip fill and re-enqueue loop; `PulseVoice.Write`,
  `PulseVoice.Scale`, `PulseVoice._resumed`, its flush-on-stop and its per-voice
  `pa_simple_new`.
- **`NullTimeline`** in its entirety - deadlines, the rearm at the nearest, the loop-period
  arithmetic - along with `Voice`'s `_timeline` field, `Voice.Schedule`, `Voice.Cancel`,
  `AudioEngine._timeline`, and the `ManualTimerBackend` the tests drive it with.
- Roughly 650 lines of platform clip machinery and 300 lines of `common/` order between them,
  replaced by about 250 lines of sink across the three platforms. **The net is a deletion of
  roughly a third of the feature's code**, and the shape is the point rather than the count.

One saving worth naming because the rest of this plan reads as cost: today ten simultaneous UI
sounds are ten XAudio2 engines, each with its own audio thread and mastering voice, because
`AUDIO.md` section 8 records that XAudio2 routes a source voice to the first mastering voice
unless told otherwise. After the port they are ten source nodes in one graph over one sink. The
same applies on the other two platforms to threads, if not to voices.

## The shape of the API

Every name below follows the rule stated above - Web Audio's vocabulary, C#'s spelling - so there
is no `connect`, no `start`, and no `currentTime` anywhere in it.

```csharp
services.AddAudio();                                    // the opt-in, unchanged

var audio = services.GetRequiredService<IAudioEngine>();
var clip  = audio.Load(File.OpenRead("chime.wav"));

clip.Play();                                            // unchanged
var voice = clip.Start(volume: 0.4f);                    // unchanged

// The graph, on the same device the engine already owns.
var context = audio.GetContext();                       // default device; cheap, opens nothing

var osc    = new OscillatorNode(context) { Type = OscillatorType.Sawtooth, Frequency = 220 };
var filter = new BiquadFilterNode(context) { Type = BiquadFilterType.Lowpass, Frequency = 800, Q = 4 };
var gain   = new GainNode(context) { Gain = 0.2f };

osc.Connect(filter).Connect(gain.Connect(context.Destination));

gain.Gain.SetValueAtTime(0, context.CurrentTime);
gain.Gain.LinearRampToValueAtTime(0.2f, context.CurrentTime + 0.05);
osc.Start();

// A processor of the application's own, running on the render thread.
// The func's initialiser is its configuration; Enqueue carries control.
var node = new AudioWorkletNode<RingProcessor>(context, static () => new RingProcessor { Decay = 0.7f });
node.Connect(context.Destination);
node.Enqueue(static p => p.Reset());
```

## Decisions

Decisions are settled unless they say otherwise. A decision marked *open* is one this plan does
not claim yet, and `Open` at the end collects them.

### D1. Rung 3, the same package, and the graph is reached from the engine

`Kolvir.Feature.Audio` stays one package in the four-folder layout. The graph is new files under
`common/` - in subfolders, the way `Kolvir.Feature.Automation` already puts its native policy in
`common/Input/`, because the policy's rule is about the *platform* folders and `common/`
compiles wholesale into each of them. `IsAotCompatible` stays true and the DSP adds no
reflection. There is no new package dependency: the sinks use the three native APIs the halves
already bind, the FFT is ours (D16), and `Vortice.XAudio2` stays scoped to `net10.0-windows`.

The graph is reached through `IAudioEngine`, which gains
`GetContext(AudioDeviceInfo? device = null)` and `HasContext(AudioDeviceInfo? device)`. There is
deliberately **no second `Add...`**: `AddAudio()` is already the opt-in, the engine is already
the process's owner of devices, and a second registration could only disagree with the first
about which `AudioDeviceInfo` means which device. As a result the one line an application
already writes is the whole opt-in for the graph, which is what "one implementation" ought to
feel like at the call site.

`GetContext()` never returns null even when there is nothing to play on - the same rule that
makes `DefaultDevice` never null - so an application that builds a graph on a machine with no
sound has no special case to write.

The cost is real and is accepted rather than argued away: an application that references the
package only for a beep now links the graph as well, because the beep is implemented on it.
`AUDIO.md` section 1's "no mixing graph in this feature" was part of what such an application
did not ship, and it is gone. Rung 3's established cost - the package is already a package
because most applications never make a sound - is unchanged, and no new rung is proposed.

**Rejected:** a separate `Kolvir.Feature.AudioGraph` package. It would be two packages
describing one device and one set of contexts, and the beep path would have to reach across the
boundary to the graph, so the split would buy nothing but a resolution question.

### D2. One implementation: `Play`, `Start` and `Voice` become a facade over the graph

This is the decision the port turns on, and it is an explicit reversal of the usual "add, do not
replace" instinct: there is **one** implementation of playback, and it is the graph.

`AudioEngine.Start` resolves the device, asks it for a context, and builds three nodes:

```csharp
var source = new AudioBufferSourceNode(context, clip.Buffer) { Loop = loop };
var gain   = new GainNode(context) { Gain = volume };
source.Connect(gain).Connect(context.Destination);
source.Start();
return new Voice(clip, device, context, source, gain);
```

Every member of the returned `Voice` maps onto exactly one node operation, and nothing about the
public contract changes:

| Member | After the port | What is preserved |
|---|---|---|
| `AudioClip.Play(device, volume)` | `Start(device, loop: false, volume).Detach()` - untouched | fire and forget, still no handle kept |
| `AudioClip.Start(device, loop, volume)` | the three nodes above; `loop` becomes `AudioBufferSourceNode.Loop` | the same three parameters and the same returned type |
| `Voice.Volume` | `gain.Gain.Value = value` - a step, not a ramp | changing it is heard at the next quantum, so 2.9 ms rather than the current 20 ms block |
| `Voice.Pause()` | schedule `gain` to 0 over 5 ms **and** schedule `source.Stop()` at the same instant, then dispose the source and remember `Position` | `IsPaused` becomes true immediately; every other voice is untouched |
| `Voice.Resume()` | a new source at the remembered offset, then ramp `gain` back up over 5 ms | the sound continues from where it was |
| `Voice.Stop()` | `source.Stop()` and dispose both nodes | still raises no `Finished` handler |
| `Voice.IsFinished`, `AddFinishedHandler` | the source's ended event, delivered by `Voice.End` through `BeginInvoke` | one notification, on the UI thread, never for a stop |
| `Voice.IsLost` | the context's `SinkLost`, mapped to `Lost` for every voice on it | stops; does not migrate to the new default |
| `Voice.Position` | **unchanged** - the clock rule, `PositionLocked` and `ClampPosition` | exactly as `AUDIO.md` section 3 describes it |
| `NullTimeline` | the null sink | a silent machine still finishes a clip when it would have been heard |

Three of those deserve their reasoning rather than their row.

**`Pause` is stop-and-recreate, not suspend.** A context-wide `SuspendAsync()` would pause every
voice on the device, which is a visible change for any application that plays two sounds at once.
A non-spec `SourceNode.Pause()` would put a platform-shaped member on the very first node and
give up the claim that this API is Web Audio shaped on day one. The spec's own answer for "I want
continue from here later" is a new source started at an offset, which is precisely why
`Start(when, offset, duration)` takes an offset at all; so the facade records `Position` and
does that. The 5 ms gain fade at each end is the one part that is ours: a source stopped at a
quantum boundary is a step discontinuity, and a step in a running sound is a click. **That makes
the fade and the stop one scheduled pair**, `LinearRampToValueAtTime(0, t)` and `Stop(t)` with
the same `t`, because an immediate `Stop()` truncates the ramp and produces the very click the
ramp was added to prevent. It is also why `Start(when, offset, duration)` and `Stop(when)` are
part of stage 1 rather than a later convenience: the facade cannot be written without them.

**When nothing is rendering, the fade is skipped.** On a `Suspended` context a scheduled ramp
and a scheduled stop are never rendered, so a scheduled `Pause` would leave the source alive and
`Position` unfrozen - a stuck voice rather than a paused one. `Pause` therefore stops the source
immediately when the context is not `Running`, which is safe because there is no sound to click:
the ramp exists for a graph that is making noise, and a context that is not running is not. A
context whose sink has failed needs no special case, because it is still `Running` and still
rendering into the void (D19) - so its ramp renders, silently, and the stop lands on time.

This is a deliberate behaviour change and is recorded in D22.

**`Volume` is a step, not a ramp.** All three platform halves currently apply volume as a step -
a source-voice property on XAudio2, a queue parameter on CoreAudio, a per-block multiply on
PulseAudio - and `AUDIO.md` describes the effect as the next block boundary. Silently smoothing
a property that the documentation says is immediate would be a lie about what assignment does. A
caller who wants a fade has `gain.Gain.LinearRampToValueAtTime`, which is the whole reason the
param exists.

**`Position` is untouched.** It is the clearest evidence that the port is a facade rather than a
rewrite: the clock rule, the wrap, the clamp at the end and the frozen position while paused all
survive verbatim. What it loses is the `_timeline` field and the null branch, because there is
no longer a second kind of voice.

`Voice` also stops being where state changes on the platform thread. `source.Ended` is raised by
the renderer and reaches `Voice.End` the same way today's `Ended` does, so `Voice.End`'s
existing rule - transition under its own gate, then post the handler - is unchanged in shape and
now has one caller instead of five.

**Rejected:** keeping the old path for the beep and the graph for everything else. Two
implementations of volume, looping and end detection is the thing the port exists to remove, and
the second one would have no test that the first one does not have.

### D3. The platform seam becomes enumerate plus a sink

`IPlatformVoice` and `IPlatformAudio.Open` are deleted. The seam becomes:

```csharp
internal interface IPlatformAudio
{
    string Path { get; }
    string EmptyReason { get; }
    IReadOnlyList<PlatformDevice> Enumerate();
    int PreferredSampleRate(PlatformDevice device);
    IPlatformSink OpenSink(PlatformDevice device, int sampleRate, int channels);
}

internal interface IPlatformSink : IDisposable
{
    string? Failure { get; }             // why no stream could be opened, or null
    TimeSpan? OutputLatency { get; }     // where the platform can say, and only then
    void Start();
    bool TryWrite(ReadOnlyMemory<byte> block);                           // room now, or false
    ValueTask WriteAsync(ReadOnlyMemory<byte> block, CancellationToken ct);  // completes when accepted
    void Stop();
}
```

`PreferredSampleRate` exists so that a context can be constructed - cheaply, suspended, with no
sink - at a rate the device will accept. It is one line per half and each one is a fact
`AUDIO.md` section 2 already established: PulseAudio reads it from the `pa_sink_info`
enumeration already running, CoreAudio reads `kAudioDevicePropertyNominalSampleRate`, and
**Windows cannot answer it at all**, because XAudio2 2.9 has no device details - so the Windows
half answers 48000 and lets XAudio2 resample to the device, which is exactly what it does today
for a 44.1 kHz clip. That asymmetry is recorded rather than papered over.

What a sink is *not* asked to do, and this is the whole argument: no looping, no pause, no
volume, no position, no end detection, no per-stream device aiming after the fact. Those are six
behaviours that today exist three times. A sink is: open at this rate and channel count, take a
block if there is room, re-take it when there is, stop, dispose.

**Two entry points rather than one, so the common case never touches async machinery.**
`TryWrite` is the fast path and returns false without awaiting anything; `WriteAsync` is what the
driver calls only when `TryWrite` declined, and its `ValueTask` completes when the block has been
accepted. In normal operation the async path is never entered, so it allocates nothing. A
`ValueTask` may be awaited **once** - the driver must not hold one and await it twice, which is
the single rule `ValueTask` imposes and the only way this interface is easy to get wrong.

`Path`, `EmptyReason`, `Devices` never empty, `DefaultDevice` never null, `Refresh()`, and
decoding throwing on a bad stream are all unchanged, and the null device still answers "no
hardware" - it is now an implementation of `IPlatformSink` rather than a branch (D4).

### D4. The sink is pull-shaped, and never blocks the render thread

The most promising shape, tested here as a decision rather than assumed: **the graph renders a
block on a thread we own and then hands it to the sink, waiting only when the sink says there is no
room.** That makes each platform's buffer-completion callback into "there is room again" rather
than into a place where graph code runs.

**Non-blocking is the deliberate part.** The sink answers `TryWrite` rather than accepting a
blocking `Write`, so nothing in the feature parks a thread on a device, and the option of servicing
several devices from one thread later stays open (below). The driver is two lines:

```csharp
if (!sink.TryWrite(block))
{
    await sink.WriteAsync(block, cancellationToken);   // the rare path, awaited once
}
```

**The rule that makes that safe: a suspension must resume on the render thread, never on the pool.**
An `await` that completes on a `ThreadPool` thread would silently move the graph onto the pool -
losing the realtime priority the dedicated thread exists for, and making the one-thread design
impossible to build on. So the driver owns a **single-threaded pump**: a custom awaiter over the
sink's completion signal, so the continuation is posted back to the same thread that suspended. A
custom awaiter is preferred to a `SynchronizationContext` because it keeps the suspension
allocation-free and removes the question instead of configuring an answer. Without that rule the
async sink is a way of accidentally not having an audio thread at all, and it is stated here rather
than discovered in a profiling session.

- **Windows.** `TryWrite` copies the block into a free slot of a three-buffer ring and
  `SubmitSourceBuffer`s it, returning true; with no free slot it returns false and completes the
  pending `WriteAsync` from `BufferEnd` on XAudio2's own thread. That callback is now three
  instructions - copy nothing, `Interlocked.Decrement`, complete the awaiter - because XAudio2 calls
  it on its own thread. `VoiceError` sets a failed flag that the next `TryWrite` turns into a
  reported failure rather than an exception.
- **macOS.** The same shape over a free list: `TryWrite` copies into a free buffer and enqueues it,
  and with no free buffer it returns false and completes the pending `WriteAsync` from
  `OnBufferDone`.
- **Linux.** The one half that is not a small change, because `pa_simple` cannot answer "is there
  room" - which is exactly why it blocks. A capacity-aware PulseAudio sink means `pa_stream`, whose
  mainloop is driven **from our own thread** with `pa_mainloop_prepare`, `pa_mainloop_poll` and
  `pa_mainloop_dispatch` alongside the driver's wakeup event, rather than a second thread parked in
  the server's loop. That replaces the simplest code in the feature with the most fiddly, and it is
  the one place a mistake is both easy to make and inaudible in CI. Risk 1 absorbs it deliberately
  rather than discovering it later.

The ring is **three blocks** on Windows and macOS: one being filled, one queued, one playing.
Three is what bounds a late render to one block without a gap, and on Windows it is comfortably
inside `XAUDIO2_MAX_QUEUED_BUFFERS`, which is 64 - a number that matters only if the ring is
ever made configurable, but is worth recording because exceeding it makes `SubmitSourceBuffer`
block inside the renderer and turns a policy of ours into a policy of XAudio2's.

**Rejected: the callback-driven design,** where the platform's buffer-completed callback renders the
next block and no thread of ours exists. Two reasons survive, in order of weight.

1. It puts graph code on a thread we do not own, cannot name in a diagnostic, and cannot order.
   XAudio2 delivers `BufferEnd` on its audio thread; AudioToolbox delivers a queue callback on one
   of its own. Neither is a place to make a virtual call into a user's DSP that may take three
   milliseconds, and a render we own is a render we can time, profile and reason about. **The
   capacity-aware sink takes this objection away without adopting the design**: the callback now
   only completes a pending write, while the graph stays on our thread.
2. It would make `OfflineAudioContext` (D20) a special case instead of the same renderer with a
   different driver.

A third reason used to stand here - that `pa_simple` has no callback at all, so the design could not
compose with the Linux half - and it has expired, because the Linux sink is `pa_stream`, which does.
It is recorded rather than deleted: it was why the two shapes were not equivalent when this was
first written, and it is no longer available.

What the callback design buys is one fewer thread per context and pacing with no buffer at all. The
thread is one per device and already existed per voice; the buffer is one ring. Both are worth less
than the two objections above.

**Deferred, and now cheap: one audio thread for the whole process.** JACK, ASIO and CoreAudio's HAL
all service every stream in a process from one callback thread; here that would be one thread that
dispatches audio work the way the pool dispatches tasks and does nothing else. **The non-blocking
sink is what makes this a scheduling change rather than a rewrite**: every sink already answers "is
there room" and completes a pending write, so a shared pump waits on the union of those signals and
dispatches the continuations - neither the graph nor any sink changes, and no platform half is
touched. What it used to cost was a capacity-aware rewrite of all three halves, which is why it was
rejected; **that prerequisite is now paid up front**, so the remaining work is the pump.

What a shared thread would still cost is **isolation, not thread count**. It means a shared deadline
budget, a shared failure domain - a hung worklet takes down all audio rather than one context - one
priority for everything, and harder attribution when a block arrives late. And the count it
optimises is already one: one context per device, and a desktop application typically has one
device. **So one thread per context stays, and the scheduler is deferred rather than rejected**, to
be adopted if contexts ever multiply beyond devices - a future afternoon rather than a future
rewrite. **Ruled out either way: a scheduler with more than one worker.** Work stealing across
workers reintroduces the per-block scheduling jitter this whole design exists to avoid; a shared
pump is only sound because it is single.

**Rejected: the `ThreadPool`.** The pool variant is what this design degrades into if the `await` in
the driver completes wherever it likes, which is the trap the rule above forbids. Four things are
wrong with it, in order of weight:

- **The continuation lands on the pool.** That is the concrete form of the trap: the graph silently
  moves off its thread, losing the priority that thread was created for (D7) and closing the door on
  the scheduling change above.
- **Pool starvation against a 2.7 to 5.8 ms deadline.** .NET injects pool threads on the order of
  hundreds of milliseconds, so a burst of application work becomes an audible dropout rather than a
  late continuation.
- **No reliable realtime priority on a shared thread.** Raising a pool thread's priority changes
  whatever else happens to land on it; a dedicated thread can be named and prioritised with no side
  effects.
- **A continuation allocated per block**, 344 times a second, where the design allocates at most one
  per genuine suspension (D18).

Nothing in the design *requires* a dedicated thread - the renderer owns none, and only the realtime
driver has one - so the pool stays available to an application that wants it:
`Task.Factory.StartNew(..., TaskCreationOptions.LongRunning)`. The shape of the API and the kind of
the worker do not have to agree, which is also why D7's transitions can be `Task`-returning over a
dedicated thread without the two contradicting each other.

**Ranked by effort**, which is the question the three halves are actually going to be judged on -
and the ordering has inverted since the sink stopped blocking. **Windows and macOS are nearly
free**: each already knows its free ring slots or its free buffers and already signals on
completion, so the change is where the signal goes - it completes a pending `WriteAsync` instead
of setting an event a parked thread wakes on. **Linux is the work**: `pa_stream` with our own
thread driving the mainloop, replacing `pa_simple` where it currently costs one function call,
and `pa_stream_get_latency` where `pa_simple_get_latency` used to be free. A sink is still a
smaller surface than a voice, so all three remain deletions with a loop bolted on; it is only
that the Linux loop is no longer trivial.

### D5. Float everywhere; non-interleaved in the graph, interleaved at the sink

The graph's sample type is `float` in [-1, 1] with values **permitted outside that range**, and
planes are **non-interleaved** - one contiguous 128-float array per channel.

Float, because every operation in the inventory accumulates (summing, a gain multiply, a
biquad's recursion, a convolution) and 16-bit accumulation quantises on every addition.
Permitted outside [-1, 1], because a gain of 2 followed by a gain of 0.5 is unity and clamping
between them would make it a distortion instead; the destination is the only place that clamps,
and it clamps once as it writes.

Non-interleaved, because that is what a node wants - per-channel filter state, per-channel
mixing, per-channel analyser rings - and because all three sinks are equally happy to be handed
the result of a single interleave. The interleave happens once, in the destination, into the
sink block, and the sink therefore takes interleaved little-endian float32, which is the native
sample format on all three: `PA_SAMPLE_FLOAT32LE`, `WaveFormat(rate, 32, channels)` as IEEE
float, and the AudioQueue format with `kAudioFormatFlagIsFloat`.

**The clip format moves with it.** `WavAudioClipReader` today converts everything to 16-bit
signed PCM on the stated ground that the platform halves want one format to open a stream with.
After the port the sink wants float, so the reader produces float planes, and `AUDIO.md` section
6's rationale survives with a different answer rather than being abandoned (D22). Two things are
bought: `PulseVoice.Scale`'s int16-to-float conversion and the equivalent work the other two
halves get from their platforms both disappear, and a 24-bit or float WAV keeps its resolution
all the way into the mixer instead of being quantised at load.

### D6. The quantum is 128 frames; the block is the sink's

Every node's `Process` is called once per **128-frame quantum**, always, at the context's rate.
A sink block is whatever the sink can take, and the destination chooses it as a whole number of
quanta - two by default, which is 256 frames or 5.8 ms at 44.1 kHz, small enough for a UI sound
and large enough that the render thread is not woken 344 times a second. `TryWrite` takes a block
whose length is a whole number of quanta, so a block is never a partial one.

Why the quantum must be fixed rather than equal to the block: node behaviour must not depend on
the device's buffer size. A biquad's coefficient recomputation, a delay line's feedback tap, and
`AudioWorkletNode`'s 128-sample contract all become block-dependent otherwise, and the same
graph would render differently on a machine whose device has a different buffer. That is exactly
the reason the spec fixes 128, and it is also what makes a user's `Process` portable: it is
always 128 frames, on every platform, for ever.

The consequence is that automation events fall *inside* a quantum, which D11 handles by
splitting.

### D7. One render thread per context; one context per device; both created on first sound

`AudioContext` owns exactly one render thread, exactly one sink, and exactly one
`AudioDestinationNode`. `AudioEngine` keeps one context per device.

One context per device, because a context has one `SampleRate` and one `CurrentTime` and its
sink carries one rate; two devices at different rates cannot share either. One thread per
context rather than per node, because `CurrentTime` and the render order are shared, and two
threads rendering one graph would need two clocks and a lock between them.

**Created on first sound, in two steps.** `GetContext()` constructs the context *suspended*: no
sink is opened and no thread is created, so it is cheap enough to call from a constructor and
harmless on a machine with no sound. The sink is opened and the thread started by the first
`ResumeAsync()`, or by the resume that `Play()` and `Start()` **request** - they do not wait for
it, and the section on the state machine says why they need not. An application that never plays a
sound therefore has no render thread, no sink and no graph, which is the rung-3 promise an eager
context would break and is the same rule `NullTimeline` follows today.

What that costs, quantified as far as it goes:

- **First sound.** Today a `Play()` opens a per-voice platform stream; after the port it opens a
  sink and prefills one block. The open is not new. The prefill is `baseLatency`, about 5.8 ms
  at the default block, and that is the added latency to the first beep.
- **Idle context.** A real device wants samples continuously, so a context with no sources, no
  pending automation and no tails still writes a zeroed block: one memcpy per 5.8 ms, about 2 µs
  per block or **0.03 % of one core**, plus one parked thread and whatever the sink itself does.
  Against that, an application with ten simultaneous UI sounds goes from ten native threads and
  ten mastering voices to one of each, so the port is cheaper overall for any application that
  plays more than one sound.
- **Memory.** Each node allocates its own planes once, when it is created: 128 floats times sixteen
  channels times its input and output ports, whether they are used or not - about 16 KB for a
  two-port node. Nothing per quantum, and nothing per context beyond the block. **Corrected during
  stage 0**: the plan first said one pool per context sized and never resized; a per-node arena is
  the same promise (allocated once, never grown) without a cap on how many nodes a graph may have,
  and without a slot table to keep consistent. What it costs is the worst-case channel count per
  port, which is 16 and unlikely to be reached.
- **Deliberately not done:** closing an idle context's sink after a timeout. It would trade the
  click-to-beep latency of an open for not holding a device, and nobody has the number that
  would justify picking a timeout. `Open`.

**Two lifetimes, and they are not the same one.** No, a C# `Thread` is not created every time
playback starts: the render thread lives as long as the context, and the sink lives as long as
the running state.

- **The thread is created once, on the first resume request for that context** - never by `Play()`,
  and never a second time. `SuspendAsync()` **parks** it on an event rather than joining it, and
  `CloseAsync()` is the only thing that ends it. A pause and a resume therefore cost neither a
  thread nor a thread start, and a thousand of them cost the same as one.
- **The sink is created when the context starts running and released when it stops**, subject to the
  `Open` question about closing an idle context's sink. That question is a trade between a device
  held open writing zeroed blocks - the 0.03 % of a core measured below - and reopening with the
  5.8 ms prefill on resume. It is *that* trade and not a thread-lifetime trade, and nobody should
  later couple the two: coupling them turns every pause into a thread teardown and every resume
  into a device open, which is a click plus the open latency each time.

**The thread is a specific kind of thread**, because a realtime thread has properties a generic one
does not:

- A real `Thread`, never a `ThreadPool` work item. The pool can be starved, and parking a pool
  thread for the life of a context is precisely the abuse that starves it.
- **Named after the device** - `Kolvir audio (Speakers)`. A name shows up in a debugger's thread
  window and in a crash dump, which is how someone will chase the dropout the native sinks risk;
  an unnamed thread is an anonymous stack in both.
- `IsBackground = true`, so a forgotten context cannot keep the process alive.
- **Default priority.** Priority is already `Open` and is not decided here.
- **It never spins.** Running and silent is one zeroed block per 5.8 ms, the 0.03 % figure below;
  suspended is parked on an event and consuming nothing.

**The count is one thread per context and one context per device**, so the "ten simultaneous UI
sounds" line below still reads as ten native threads down to one.

`AudioContext` is also publicly constructible, for an application that wants a graph on a
context of its own; those contexts get a thread and open their own sinks, which is the price of
building your own. Two sinks on one device is legal - the platform mixes - and the documented way
to avoid it is `HasContext`.

**The state machine.** `AudioContext.State` is `Suspended`, `Running` and `Closed`, and each
transition does one thing:

- `Suspended` at construction, which is what makes `GetContext()` cheap (above).
- `ResumeAsync()` sets the request and returns a `Task` that completes when the render thread
  reports the sink running - so `Running` means the device has something to play, not that a thread
  exists. **The render thread opens the sink**, never the caller, and it is the same thread every
  time: the first resume creates it and later ones unpark it (see *Two lifetimes* above).
  `SuspendAsync()` parks it and stops rendering, and `CurrentTime` stops at the last quantum the
  renderer finished. The sink is deliberately not flushed, so up to one block already written is
  still heard; whether that is the right reading of a pause is `Open`.
- `CloseAsync()` disposes the sink, stops and joins the render thread, freezes `CurrentTime`,
  disposes the graph with it, and leaves the context `Closed` for good. Every later call on the
  context or on one of its nodes throws `ObjectDisposedException`. **A pending `WriteAsync` is
  cancelled rather than waited out**, so the join has nothing to sit behind: there is no "up to one
  sink block" caveat left, because the sink never blocks.

**All three return a `Task`, and the `Async` suffix is not decoration.** A Task-returning method
without the suffix is itself a C#-convention violation given D-spelled names (`ResumeAsync`,
`SuspendAsync`, `CloseAsync`, and `StartRenderingAsync` in D20), so this is a consequence of the
naming rule rather than a separate taste.

The reason is not the browser's. A browser's `resume()` returns a promise because its audio thread
is on the other side of a process boundary; **this `Task` exists for a completely different reason:
to keep blocking device I/O off the UI thread.** That distinction is worth writing down because the
two look alike and are not - the rule in D17 that deletes browser machinery crossing a realm we do
not have does **not** apply here, and a later reader must not use it to undo this. Deleting a
realm-crossing device saves nothing; moving a device open off the UI thread saves a stall.

Three corrections to the argument this decision replaces, because each was a real mistake rather
than a matter of taste:

- **One sink block was never a bound.** `CloseAsync()` joins the render thread, and the render
  thread was parked inside a blocking `Write`, whose entire job is to block until the device has
  room. A PulseAudio server that has stopped answering, an XAudio2 stall, a CoreAudio device that
  stopped pulling - each turned 5.8 ms into an unbounded wait on the UI thread. D19 promises the
  render thread never blocks *on the UI thread*; it never promised the render thread is not blocked.
  **The non-blocking sink closes this from the other side**: there is no blocking write to sit
  behind, so a pending one is cancelled instead of waited out. The correction still stands as the
  reason the shape is asynchronous, because a cancellation is not something a synchronous call on
  the caller's thread could ever perform.
- **`ResumeAsync()` is the worse of the two.** Opening a device is the operation most likely to
  stall against a misbehaving driver - a PulseAudio connect, a CoreAudio queue, an XAudio2 engine
  and mastering voice. "The open is not new" was true and irrelevant: today it happens on a
  voice's own path, and here it would happen on the caller's thread.
- **The blocking is not a completion signal, so it must not be a Task-returning wrapper around
  one.** If `CloseAsync` performed the join before returning, `await` would change nothing and the
  shape would lie about the property it was introduced for. The work itself moves: `ResumeAsync`
  hands the open to the render thread and its Task completes when the render reports running;
  `CloseAsync` signals and the join is waited for elsewhere. **The UI thread does no blocking at
  all, and the Task is a completion signal rather than an offload** - which is the difference
  between this change being real and being cosmetic.

**What the Task buys, in the user's own terms:** a caller who cares can bound it -
`await context.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2))` - and a caller who does not can
drop it on the floor. Neither is available to a synchronous call, and that is the whole argument.

**The contract for the three Tasks.** Each is **idempotent**; **`CloseAsync`
wins over a `ResumeAsync` in flight**, so a close during a resume cannot leave a running context
behind; each completes when its transition is complete; and after `CloseAsync` completes **no
further `Process` call happens**. **None of them faults for an environmental reason**: absent
audio, a failed device and a missing library are reported through `Path` and the null sink, exactly
as `AUDIO.md` describes, and a context that could not open a device still transitions - to a null
sink - rather than faulting a Task nobody may be awaiting. "It never faults" is the cleanest
contract for these three and is the one that matches the rest of the feature.

**`Play()` and `Start()` stay synchronous**, and they no longer call a `ResumeAsync()` at all:
a source touches no device, so they request a `ResumeAsync()` and return without waiting for it.
`Voice.Pause()` and `Voice.Stop()` stay synchronous for the same reason. **Nothing is lost by not
waiting**, and it is worth showing rather than asserting: `CurrentTime` does not advance until
frames are rendered, so a source started at `CurrentTime` begins at frame zero of the first block
the sink accepts. The first beep does not lose its attack to the asynchronous open - it loses
nothing at all.

**Latency, reported rather than promised.** `BaseLatency` is the number the graph can honestly
give: the prefill plus one quantum, which is one block plus 2.9 ms at 44.1 kHz. `OutputLatency`
**always has a value**, and says which kind it is: measured where the platform can measure it -
PulseAudio can, through `pa_stream_get_latency` - and otherwise the base latency plus one sink
block, flagged as an estimate. `null` is deliberately not an option, because a caller aligning
anything to the audio has nothing to subtract against a null, and a flagged estimate is a number
it can use with its eyes open. `AUDIO.md` section 10 says latency is not a goal; this is that
sentence quantified, and the flag is what keeps it honest.

**Nothing owns a window.** A context is not attached to a window and a window closing does not
close one, which is the same rule the engine already follows: a device belongs to the process,
not to a window that happened to be in front. The application disposes the context, and the
engine disposes the contexts it created when it is disposed.

### D8. `CurrentTime` is frames rendered; `Voice.Position` stays a clock estimate

`AudioContext.CurrentTime` is `_framesRendered / SampleRate`, accumulated by the renderer.
Monotonic, exact, the same value in realtime and offline, and unaffected by how late the render
thread was.

That is deliberately **not** the rule `AUDIO.md` section 3 sets for a voice's position - "the
position is computed, never accumulated" - and the two are not in conflict, because they answer
different questions. `Voice.Position` answers *where is the user's ear*, which is a clock
question: a counter advanced by a callback is wrong the moment the callback is late.
`CurrentTime` answers *which sample am I computing*, which is a frame question: a clock there
would skip samples when the render thread stalled, and every automation event and every
scheduled `Start(when)` would slip relative to the audio the graph actually produced. `AUDIO.md`
already describes the difference from the other side - "the position is the clock's and the end
is the device's" - and D22 records the sentence that has to be added.

The same reasoning decides the null sink's pacing, and it is the one place the null sink needs a
real wait: it computes each block's wall-clock deadline from the frames rendered and waits until
then, rather than waiting a fixed interval. A `Thread.Sleep(blockMs)` in a loop would drift by
the system timer period - the spike in `AUDIO.md` section 9 measured `Sleep(1)` at 14.9 ms - and
`CurrentTime` would then run at the wrong rate on precisely the machines nobody is watching.

### D9. `IAudioNode` is the edge; `AudioProcessor` is the work; the graph owns every buffer

```csharp
public interface IAudioNode : IDisposable
{
    AudioContext Context { get; }
    int NumberOfInputs { get; }
    int NumberOfOutputs { get; }
    ChannelCountMode ChannelCountMode { get; set; }
    ChannelInterpretation ChannelInterpretation { get; set; }
    int ChannelCount { get; set; }

    IAudioNode Connect(IAudioNode destination, int output = 0, int input = 0);
    void Disconnect();
    void Disconnect(IAudioNode destination);
    void Disconnect(IAudioNode destination, int output);
    void Disconnect(IAudioNode destination, int output, int input);
}

public abstract class AudioProcessor : IDisposable
{
    public virtual ReadOnlySpan<AudioParamDescriptor> ParameterDescriptors => [];  // read once, at construction
    public abstract TimeSpan TailTime { get; }
    public abstract void Process(in AudioQuantum quantum);   // render thread, 128 frames, no throw
    public virtual void Dispose() { }
}
```

`ParameterDescriptors` is the shape a processor declares its parameters in, and it arrives with
`AudioWorkletNode` in stage 5: stage 0's three nodes build their parameters themselves, so there is
no descriptor for the renderer to read yet and the member does not exist until it has a caller.

Two types rather than one, because `IAudioNode` is what an application names when it wires
things up and `Connect` needs nothing else, while `AudioProcessor` is what actually runs - and
it must be public, because `AudioWorkletNode`'s processing is the user's code (D17). A built-in
node is a sealed public class implementing both. The separation is what keeps the contract
honest: a built-in node cannot have a laxer `Process` than a user's, because it is the same
interface. And because a node constructs the processor from the func it is given and owns it
(D17), `AudioProcessor` is `IDisposable` with a virtual no-op default - a processor with nothing
to release writes nothing, and one holding a buffer overrides it.

Buffer ownership, stated absolutely, because every realtime bug in a graph of this shape comes
from getting one of these wrong:

- The graph owns every buffer. A node never allocates one, never holds one past its own
  `Process` call, and never stores a span somewhere it could read later.
- Each `Process` receives, per input, planes that are **already summed across all connections
  and already mixed to the node's input channel count**. A node does not know, and cannot find
  out, how many things are connected to it.
- Each `Process` receives, per output, planes that the renderer has freshly zeroed. A node
  writes its output and must not read it first.
- An input with nothing connected is a shared all-zero plane, so a node never branches on "there
  is no input". A node with nothing connected to it may be skipped or asked to process; either
  way its output is silence.
- Fan-out is safe because consumers only read; the plane lives until the end of the quantum. A
  node that wants to accumulate uses the summing the renderer already did, which is why
  `GainNode` never has to know about fan-in.
- Planes come from an arena the node owns, allocated when the node is created and never resized.
  **Corrected during stage 0**: this was one pool per context, which needs a cap on nodes; a
  per-node arena keeps the same "allocated once, nothing per quantum" property and has no cap.

`TailTime` is how long a node keeps producing sound after its input goes silent: zero for
`GainNode`, the decay for a biquad, the delay for a `DelayNode`, the impulse length for a
convolver. It is used to retire a disconnected node after its tail rather than to decide when an
offline render stops (D20 says why).

### D10. Work travels as commands; everything lands at a quantum boundary

The UI thread never touches a node's render-side state. `Connect`, `Disconnect`, node creation,
and **any delegate the application wants run against a processor** are enqueued into one
per-context single-producer/single-consumer ring; the render thread drains the ring at the top of
each quantum, applies the whole batch **before** rendering that quantum, and only then renders.

One ring, two payload kinds. A **topology** command says "make this edge" or "retire this node";
a **work** command is a delegate reference the render thread invokes with the object it is
addressed to, which is how D17's worklet gets its cross-thread entry points without a message
port. Generalising the ring rather than adding a second one is the whole point: two mechanisms
for "something the render thread must do between quanta" is the same disease as two spellings of
one API.

Why commands rather than a copy-on-write graph published atomically: a snapshot allocates a new
graph on the UI thread and hands the render thread a new object every time anything changes,
which changes node *identity* under everything that keeps state across a quantum - a delay
line's ring, a biquad's recursion, a convolver's partitions, an analyser's window. That state
would then have to live outside the snapshot, and the snapshot would buy nothing but
indirection. A command ring keeps identity stable and changes only the edges.

Why the batch is applied before the quantum rather than during it: the graph a listener hears is
always a graph that existed in full. There is never a half-connected state, and there is never
an ordering question about which of two connections was made first - and a delegate that mutates
a processor runs between quanta, never inside one.

The cost is bounded: the ring holds 256 commands; the render thread drains until it is empty but
stops after 64 in a quantum, so a UI thread in a loop cannot starve the renderer and anything left
waits for the next quantum. A **full ring drops the newest command and increments a
`DroppedCommands` counter**, because a render thread with no room to block and no room to throw
must not do either. That counter is the one thing about the policy worth reading: a dropped
topology command is a missing edge and a dropped work command is work that never happened, and
both are application bugs that would otherwise be silent. It is a public counter on the context,
not a member of any node.

Node retirement works the same way. `Dispose()` on the UI thread marks the node retired and
enqueues the retirement; the render thread unhooks it and returns its planes to the pool at the
end of that quantum. Using a node after that throws `ObjectDisposedException`, which is an
ordinary programmer error, not a device condition (D19).

Automation does not travel this way. An `AudioParam` event carries a `when` in context time, so
it lives in the param's own timeline and is evaluated by the renderer when the render position
reaches it (D11). Three mechanisms, because they have three jobs: topology is "now", work is "as
soon as there is a gap between quanta", and automation is "at a time".

### D11. `AudioParam` is a subsystem, not a property

Members: `Value` (read/write), `DefaultValue`, `MinValue`, `MaxValue`, `AutomationRate`, the six
scheduling methods, `CancelScheduledValues` and `CancelAndHoldAtTime`.

**The timeline is an immutable snapshot, published by the UI thread.** Each param keeps an
ordered list of events; inserting one rebuilds an immutable array and swaps a volatile reference
to it. The render thread reads the current snapshot once per quantum and evaluates it, taking no
lock. `Value`'s getter evaluates the same function on the UI thread, so what an application
reads and what the renderer renders cannot disagree - they are one pure function of one list.
The rebuild is O(n) per insertion, which is nothing for the tens of events a hand-built envelope
has, and the cap below exists so that "nothing" stays true.

**The cap is 4096 events per parameter**, which is the floor the spec requires implementations
to support. The 4097th is refused with an `InvalidOperationException` naming the cap. A browser
logs and drops; the plan prefers a loud refusal, because a silently discarded automation event
is the least debuggable failure in this whole feature. *Open*, if a use case wants a bigger cap
or a different refusal.

**a-rate versus k-rate.** `ARate` means the parameter has a value per sample in the quantum and
a node may read 128 of them; `KRate` means one value for the whole quantum, taken at its start.
Which is which is fixed by the spec and exposed read-only: `GainNode.Gain` is a-rate,
`AudioBufferSourceNode`'s `PlaybackRate` and `Detune` are k-rate, `BiquadFilterNode`'s four
parameters are a-rate, `DynamicsCompressorNode`'s four are k-rate, `StereoPannerNode.Pan` and
`DelayNode.DelayTime` are a-rate, and an `AudioWorkletNode`'s parameters take their rate from
the descriptor, defaulting to a-rate.

Two rules follow, and they are what "a-rate" actually costs:

- **A constant a-rate parameter is computed once.** If the timeline produces the same value at
  the quantum's start and its end, the node is told the value is constant and reads one number.
  The spec permits this and it is what makes an unautomated gain free.
- **A k-rate parameter still follows the timeline.** It is sampled at the quantum's start; an
  event inside the quantum takes effect at the next one. That is the entire difference, which is
  why a k-rate and an a-rate parameter with the same slow ramp sound the same and differ only on
  a step.

**The straddling quantum.** A quantum covers `[t0, t0 + 128/rate)`. The renderer splits it at
every event that falls inside, and evaluates each segment by the rule its event carries:

- *No event in the window* - the value is whatever the segment in force says, computed 128 times
  for a ramp or a target and once otherwise.
- *`SetValueAtTime(v, t)`* - the previous segment's value on `[t0, t)`, then `v`. One split.
- *`LinearRampToValueAtTime(v1, t1)`* from the previous event's value `v0` at `t0p` -
  `v(t) = v0 + (v1 - v0) * (t - t0p) / (t1 - t0p)`.
- *`ExponentialRampToValueAtTime(v1, t1)`* - `v(t) = v0 * (v1 / v0)^((t - t0p) / (t1 - t0p))`.
  `v0` and `v1` must be non-zero and of the same sign; the spec leaves that case undefined and
  this plan refuses it when the event is *inserted*, because the value at `t0p` is computable
  then and an undefined ramp would otherwise be debugged by ear.
- *`SetTargetAtTime(v1, t1, tau)`* - `v(t) = v1 + (v0 - v1) * exp(-(t - t1) / tau)`. It
  approaches `v1` and never reaches it, and a later event takes over at its own time regardless.
  `tau = 0` is refused rather than special-cased.
- *`SetValueCurveAtTime(curve, t1, duration)`* - linear interpolation across the curve over
  `[t1, t1 + duration)`, with the curve copied at call time. The spec forbids any other event
  inside that window, and this plan enforces the exclusion by refusing the second event, because
  the spec's model is that the curve owns its window.
- *`CancelScheduledValues(t)`* removes every event at or after `t`, which leaves whatever
  segment was in force before it - and for a ramp in progress that means the value falls back to
  the ramp's start. That is the spec's behaviour and it is exactly why the next method exists.
- *`CancelAndHoldAtTime(t)`* removes the events after `t` and freezes the value computed at `t`
  as a synthetic `SetValueAtTime`. It is the one that a naive implementation gets wrong, and a
  test should pin it: cancel a ramp half way and hold, and the value must stay at the mid-ramp
  value.

**Assigning `Value` is an event at the current render position**, not a field write, so it does
not disturb a ramp already scheduled for the future. That is the spec's behaviour, and it is the
exact place where a hand-rolled implementation diverges: `gain.Value = 0.5` during a ramp must
not cancel the ramp.

The value array for an a-rate parameter comes from the same plane pool, and the renderer fills
it before calling the owning node, so no node computes its own automation. That is what makes
`AudioParam` one subsystem instead of eight copies of the same bug.

### D12. Connections: fan-in, fan-out, ports, channel counts, mixing, and cycles

**Fan-in** is summing at the destination's input - two sources into one `GainNode` are summed
before the node sees anything, each at unity, because the spec has no per-connection gain
(`GainNode` is how you attenuate a path). **Fan-out** is one output plane read by several
consumers in one quantum, which is safe because consumers only read (D9).

**Ports** are indices: outputs `0..NumberOfOutputs-1`, inputs `0..NumberOfInputs-1`.
`ChannelSplitterNode` has one output per channel, `ChannelMergerNode` one input per channel, and
an `AudioWorkletNode` as many as its processor declares. `Disconnect` has the spec's four
overloads.

**Disconnecting something that is not connected is a no-op**, while **connecting something
impossible throws**. The asymmetry is deliberate: "it was not connected" and "it is not
connected now" have the same correct outcome, so throwing would only punish cleanup that runs
twice - which is the shape of every teardown path - whereas a silently dropped edge is a bug you
debug by ear. So `Connect` throws for an out-of-range port, a node from another context, a
disposed node, and a cycle without a delay.

**Channel count modes**, per node:

- `Max` (the default for most) takes the maximum channel count over all connected outputs.
- `ClampedMax` takes that maximum clamped to `ChannelCount`.
- `Explicit` is exactly `ChannelCount`, and the input is up- or down-mixed to it.
- `AudioDestinationNode` is `Explicit` at the device's channel count, which is why the
  destination is where a mono graph becomes stereo.
- `ChannelSplitterNode` and `ChannelMergerNode` ignore both properties, because the spec says so
  and because honouring them would make a splitter's output count ambiguous.

**Mixing** happens at the connection, in the summing stage, by `ChannelInterpretation`.
`Speakers` is the spec's table, and the coefficients are worth encoding verbatim rather than
deriving - they are `sqrt(0.5)` where a source is attenuated by 3 dB as it is folded into two
channels:

```
1 -> 2       L = R = the mono signal
1 -> 4       L = R = the mono signal; SL = SR = 0
1 -> 6       C = the mono signal; L, R, SL, SR, LFE = 0
2 -> 4       L, R pass; SL = SR = 0
2 -> 6       L, R pass; C, SL, SR, LFE = 0
4 -> 6       L, R, SL, SR pass; C, LFE = 0
2 -> 1       m = 0.5 * (L + R)
4 -> 2       L = 0.5 * (L + SL),  R = 0.5 * (R + SR)
4 -> 1       m = 0.25 * (L + R + SL + SR)
5.1 -> 2     L = L + sqrt(0.5) * (C + SL),  R = R + sqrt(0.5) * (C + SR),  LFE dropped
5.1 -> 4     L = L + sqrt(0.5) * C,  R = R + sqrt(0.5) * C,  SL and SR pass
5.1 -> 1     m = sqrt(0.5) * (L + R) + C + 0.5 * (SL + SR)
```

`Discrete` fills the available channels in order and zeroes or drops the rest, with no scaling -
which is what a splitter or merger chain wants, and the reason the mode exists.

**Cycles.** A cycle is permitted only when at least one `DelayNode` is in it, because that node
is what supplies the latency that makes the cycle computable. `Connect` walks back from the
destination to the source before adding the edge and **throws `InvalidOperationException`,
naming the cycle**, if the walk arrives without having passed a `DelayNode`. **Rejected:** the
spec-permitted alternative of muting the cycle at render time, because a silently muted graph is
the least debuggable failure mode in the feature and the check is one graph walk on a path that
runs a few times a second.

The render order is a topological sort with every `DelayNode`'s feedback edges treated as
backward: the delay reads what it wrote last quantum and writes what it will read next. So the
minimum feedback latency is **one quantum** - 128 frames, 2.9 ms at 44.1 kHz - whatever
`DelayTime` says. That matters because a tiny `DelayTime` in a feedback loop is the one place a
reader will expect sample-accurate feedback and not get it. Non-cyclic uses are sample-accurate,
including a fractional or a-rate `DelayTime`, where the read position interpolates within the
delay line.

### D13. All DSP is portable; the platform contributes only a sink

Every node in the inventory is implemented in `common/` in portable C#. Windows contributes no
XAudio2 submix voices, no XAPO effects and no `CreateReverb`, even though XAudio2 has all three
and they are faster than anything written here.

Three reasons, layered. `AUDIO.md` section 5 already refuses anything that exists on one
platform and not the others, because "the asymmetry reads as broken". An XAudio2 built-in reverb
is a different reverb from any convolver we would write, so a `ConvolverNode` that sounds like
XAudio2 on Windows and like us on macOS is a graph that sounds different by platform, which is
worse than the asymmetry the section already refuses. And an XAudio2 submix graph would mean six
sink implementations instead of one graph and one sink.

What it costs: the DSP is ours to write and ours to get right, and a native effect would have
been faster. Accepted, because the inventory is specified closely enough to implement from the
specification and correctness beats speed for a UI sound. **Rejected:** XAudio2 submix voices
with `CreateFX` (Windows-only semantics and a second graph), and any third-party DSP package (a
native blob in the deliverable, which `AUDIO.md` section 8 refused for the feature as a whole).

Where the platforms still differ after all of this is a short list, and it is the one `AUDIO.md`
section 2's table can keep describing: the sink's block size, its latency, its resampling
quality, and whether it can report a latency at all.

### D14. The inventory: sixteen nodes in, five refused

In: `AudioDestinationNode`, `GainNode`, `OscillatorNode` with `PeriodicWave`,
`AudioBufferSourceNode`, `ConstantSourceNode`, `DelayNode`, `BiquadFilterNode`, `IIRFilterNode`,
`WaveShaperNode`, `ConvolverNode`, `DynamicsCompressorNode`, `StereoPannerNode`,
`ChannelSplitterNode`, `ChannelMergerNode`, `AnalyserNode`, `AudioWorkletNode`.

Refused, each with its reason in `Non-goals`: `PannerNode` and `AudioListener`,
`MediaElementAudioSourceNode`, `MediaStreamAudioSourceNode`, `MediaStreamAudioDestinationNode`,
`ScriptProcessorNode`.

The inventory also needs three types the brief's list does not name, and they are additions to
the public surface rather than nodes: **`AudioBuffer`** (D15), **`PeriodicWave`** (the
oscillator's custom waveform, and worth a type of its own because it is a table of Fourier
coefficients with its own normalisation rules), and **`AudioParamDescriptor`** (what a processor
declares so its node can build the `AudioParam`s, D17).

`## The node inventory` below says, for each, what it is and what is genuinely hard about it
here.

### D15. `AudioBuffer`, and how a clip becomes one

`AudioBuffer` is new and public: float32, non-interleaved planes, `NumberOfChannels`, `Length`,
`SampleRate`, `Duration`, and `GetChannelData(int)` returning a writable span. Contexts create
one with `context.CreateBuffer(channels, length, rate)`, per the spec. The planes are allocated
with `NativeMemory`, so that span is over native storage from the first commit rather than over a
managed array; risk 7 is why, and it is cheaper to hold that now than to change it later.

`AudioClip` **holds** one rather than a copy of the samples, so `AudioClip.Samples` (the
internal int16 array) becomes `AudioClip.Buffer` (internal `AudioBuffer`) and the facade shares
it with the source node. `AudioClip`'s public surface - `Duration`, `SampleRate`, `Channels`,
`Play`, `Start` - does not change at all.

**Rate mismatch is the node's job, not the buffer's.** An `AudioBuffer` at 48 kHz played on a
44.1 kHz context is resampled by `AudioBufferSourceNode`, which is exactly what the spec says
and what the node already has to do for `PlaybackRate`. So a clip never needs to know an output
rate, and one clip plays on two devices whose contexts have different rates without a second
copy.

Writing to a buffer that a source is playing is the application's mistake, in the same spirit as the
ownership rule `AUDIO.md` states: the buffer behind a clip belongs to the application and the voices
belong to the engine, and neither half enforces the other's. No copy on write, no versioning, no
throw - the ownership rule is the documentation.

### D16. `AnalyserNode` does its work on demand

`Process` copies its input to its output and writes the last `FftSize` frames into a lock-free
circular buffer. Every read - `GetFloatTimeDomainData`, `GetByteTimeDomainData`,
`GetFloatFrequencyData`, `GetByteFrequencyData` - happens on the caller's thread, at the
caller's rate, and does the FFT there. `SmoothingTimeConstant`, `MinDecibels`/`MaxDecibels`,
`FftSize`, `FrequencyBinCount`, the Blackman window and the decibel scaling are all per spec.

Why not in `Process`: an FFT per quantum at 128 frames is 344 transforms a second on the render
thread, in the one place in the program that must not do real work, and it is wasted unless
someone is looking. Doing it at read time makes the cost proportional to the frame rate of
whatever is drawing the meter, and lets the read tear across a quantum boundary - which the spec
permits and every implementation does.

The transform is a radix-2 FFT of about sixty lines, `internal`, in `common/`, and it is the
same one `ConvolverNode` needs. The test project reaches it through the `InternalsVisibleTo`
that already exists, so the suite's spectral assertions do not ship a second transform.

### D17. `AudioWorkletNode`: a processor func, and the same contract

**What the user implements** is a class deriving from `AudioProcessor` (D9):

```csharp
public sealed class RingProcessor : AudioProcessor
{
    public float Decay { get; init; } = 0.5f;

    public override ReadOnlySpan<AudioParamDescriptor> ParameterDescriptors =>
    [
        new("decay", defaultValue: 0.5f, min: 0, max: 1, AudioParamAutomationRate.ARate),
    ];

    public override TimeSpan TailTime => TimeSpan.Zero;

    public override void Process(in AudioQuantum quantum) { /* render thread, 128 frames */ }
}

var node = new AudioWorkletNode<RingProcessor>(context, static () => new RingProcessor { Decay = 0.7f });
```

**It takes the func that builds the processor, not a processor.** A browser's
`new AudioWorkletNode(ctx, 'name')` has the *runtime* construct the processor and the caller supply
only the recipe; `AddModule` was the half of that we do not need, and a func is the other half we
do. **There is no `AudioWorklet` type and no `AddModule`**, because the processor is already an
ordinary type in the application's own assembly: nothing to fetch, nothing to compile, nothing to
name and nothing to resolve. Configuration is the func's object initialiser rather than a name plus
a string-keyed `processorOptions` bag, which removes a run-time lookup and a string that could be
misspelled. A null func throws `ArgumentNullException` at construction, and a func that returns null
throws `ArgumentException` from the same call.

**The func is called exactly once, at construction, on the caller's thread and never on the render
thread**, so a closure that allocates is free and the instance it returns is the one the node
renders with - there is no probe and no second instantiation. Construction then reads
`ParameterDescriptors` and `TailTime` straight off that instance, and builds the node's
`AudioParam`s from the descriptors, each with its default, its range and its `AutomationRate`.

**What the func deletes rather than decides.** Three things the instance form had to legislate stop
existing, and they are worth recording as deletions rather than quietly not doing them:

- **Sharing becomes unrepresentable.** There is no object for a caller to hand to a second node, so
  the ownership check and its `InvalidOperationException` are deleted rather than written. Two nodes
  built from one func get two processors, which is both the right default and now the only
  possibility.
- **Ownership becomes a tautology.** The node constructs what it renders, so the node disposes it
  and there is nothing else that could. The question of a caller disposing a processor its node is
  still rendering - which the instance form would have had to answer in the words `AUDIO.md` uses
  for disposing a playing clip - **stops existing rather than being answered**, because the caller
  never holds the instance at all.
- **Many nodes from one recipe is free**, which is the thing the deleted registry existed to
  provide. `Func<RingProcessor> makeRing = () => new RingProcessor { Decay = 0.7f };` and then a
  stereo pair, or sixteen voices, from the same local. The instance form would have pushed that
  caller into writing a local func anyway, so it did not remove the func - it relocated it.

**`ParameterDescriptors` is an instance member, not a static one**, because nothing looks it up
without an instance any more. The rule it used to enforce - a descriptor set describes the
processor's parameters rather than whatever state it happens to be in - survives as documentation
of intent, and the structure enforces the half that matters: the set is read exactly once, at
construction, and frozen into `AudioParam`s that never change afterwards.

**Browser machinery that exists to cross a realm we do not have is deleted, not ported.** This is
the third mechanism to go and the principle is worth stating once, because it is the one every
future worklet decision should argue from: `AddModule` exists to fetch and compile source text
across a realm boundary, the per-context registry exists to resolve a name across it, and the
message port exists because a browser's worklet has no shared memory - only `SharedArrayBuffer`
and structured cloning. Here the processor is an ordinary object on the same heap as the UI
thread. Copying a boundary we do not have buys nothing but the illusion of isolation.

**What replaces the port is what the library already has.** Application to processor: a delegate
on D10's command ring, performed by the render thread at the quantum boundary and handed the
processor instance. The node is generic in its processor, so the delegate is typed and needs no
cast:

```csharp
var node = new AudioWorkletNode<RingProcessor>(context, static () => new RingProcessor { Decay = 0.7f });
node.Enqueue(static p => p.Reset());
```

Processor to application: `Application.BeginInvoke`, which is exactly how `Ended` and
`FramePainted` already reach the UI thread. A second mechanism for the same journey was always the
wrong shape.

**Anything continuously valued belongs on an `AudioParam`**, not on a command: a param is
sample-accurate, a-rate, and thread-safe by construction, while a command that changes a
coefficient arrives at a quantum boundary and is only as smooth as the boundaries are frequent.
Most of what a browser's port traffic carries - a gain, a cutoff, a rate - is a parameter, and
saying so is the point.

**The guarantee the node gives** is the same one `Connect` gets: a worklet's cross-thread entry
points run *between* quanta, never during one. That is the only ordering promise available and the
only one that matters.

**And what the caller now owns, in the same honesty D17 applies to sandboxing.** With no port there
is no isolation. A field the UI thread writes is a field the render thread reads, with ordinary C#
semantics: a scalar write is atomic in practice and benign, and a multi-field update that must be
seen together can be observed torn, with nothing to catch it. For anything structured the answer is
double-buffering, or an `AudioParam` if it is continuously valued. **Bulk audio never travels this
way either** - nor as a boundary command - because a dropped command carrying samples is a desync
rather than a lost event; a streaming source is what a continuous feed is for (see the closing
section).

**What "runs off the UI thread" means here, and what it does not promise.** In a browser the
worklet's source text is fetched, compiled and run inside the audio render thread's realm, with a
global scope stripped of the DOM. Here there is no fetching and no compilation: the processor is an
ordinary class in the application's own assembly, running on the same render thread as every
built-in node. So:

- It is **not a sandbox.** A processor may allocate, lock, block, throw, or loop forever, and
  nothing stops it.
- It has **no thread and no privilege of its own.** It shares the one-quantum, no-allocation,
  no-lock, no-throw contract with `GainNode`, enforced by the same debug guard (D18) and by
  nothing else.
- An infinite loop in `Process` stalls the render thread; the audible result is a dropout, not a
  crash, not a hung UI, and not a context that recovers.
- What it does promise: the processor never runs on the UI thread, never has to know which
  device it is playing through, never sees an interleaved buffer, and always gets exactly 128
  frames per call.

`ScriptProcessorNode` is refused in `Non-goals`, and the reason is worth previewing here: it is
the node `AudioWorkletNode` replaced, and its two defining properties - a variable buffer size
and a main-thread callback - are precisely what made it a glitch generator.

### D18. The realtime contract, and how it is made hard to get wrong

The contract, once: `AudioProcessor.Process` runs on the render thread; it must not allocate,
take a lock, block, call the UI thread, touch a `Control`, or let an exception escape. Every
built-in node obeys the same rule, which is why the worklet is not special.

**The rule is scoped to the node render region, and the scoping is load-bearing.** The driver
around it is allowed exactly one allocation per genuine suspension - the continuation behind
`sink.WriteAsync` - and nothing else. Without that line the guard would forbid the async sink's own
continuation and the design would contradict the rule meant to protect it: `TryWrite` means a
suspension is the rare path, not a forbidden one.

Enforcement, in order of how much it actually catches:

1. **A debug allocation guard around the node walk.** In `DEBUG` the renderer reads
   `GC.GetAllocatedBytesForCurrentThread()` before and after the **node walk** - not the whole
   quantum, so the driver's one permitted continuation is outside it. The managed walk holds one
   quantum's allocation before reporting on the next consecutive allocating quantum. The native
   renderer requires three consecutive guarded quanta, resetting the streak after any clean quantum,
   and names the application's processor when it can attribute the allocation. This tolerance is
   for one-off runtime costs, not repeated node allocations: in CI, the native looping-stream test
   once observed a 6600-byte allocation after warm-up on Windows, consistent with re-JIT or type
   resolution on the render thread. A persistent allocation is still reported within about 9 ms.
   This catches the actual failure mode - a `List<T>` growing inside a hot loop - rather than the
   shape of a call, and the counter itself allocates nothing. It costs two reads per quantum in
   debug builds, which do not ship.
   - Why not a source scanner, which is the pattern `TestTimeRuleTests` established for
     `Thread.Sleep`: `Thread.Sleep` is a *syntactic* thing. An allocation is not. `new`, a
     closure, a `foreach` over an `IEnumerable`, a boxed cast, `string.Concat` and a `params`
     array all allocate in expressions that look ordinary and several are invisible at the call
     site, so a scanner would either miss most of them or forbid ordinary C#.
2. **A realtime-scope flag.** The render thread sets a `[ThreadStatic]` flag at the top of a
   quantum and clears it at the bottom; in `DEBUG`, the paths an audio thread must never take -
   the `AudioParam` setter, `Connect`, `Dispose`, `Enqueue` - assert that the flag is clear.
   That turns "I called this from `Process`" into a failure at the offending line instead of a
   lock inversion an hour later.
3. **A test that renders every node under the guard.** One parameterised test walks the
   inventory and renders each node for a few quanta under it, failing on the first allocation. A
   new node is covered when it is added to that list, and forgetting is the one gap.
4. **What is not enforced, and therefore reviewed:** the no-lock rule, the no-block rule, and
   the no-`Control` rule. Naming them as beyond the tools is more useful than pretending a check
   covers them. The no-escaping-exception rule is contained at runtime instead (D19), so a
   violation is a reported bug rather than an audible one.
5. **One design decision that removes a whole class of violation:** nodes never own buffers
   (D9). The single largest source of realtime allocation in a graph of this shape - a fresh
   buffer per node per quantum - cannot happen, because there is nothing to allocate.

**Denormals are the other realtime hazard and get their own decision.** Every recursive
structure - a biquad, an IIR filter, a compressor - decays toward zero and enters denormal
range, where x86 takes a microcoded path and a *silent* graph slows by one to two orders of
magnitude, which is the state a graph spends most of its life in. So every recursive node adds a
**1e-25 anti-denormal constant** to the state it feeds back, audible at about -500 dBFS.
**Rejected:** flushing to zero by setting the MXCSR flush-to-zero bit, because it is per-thread
SSE state reachable only from unmanaged code, with no portable managed API, and because setting
it would be a process-wide policy applied from a thread we merely happen to own.

### D19. Failures: absence is silent, a graph error throws, and a bad processor is contained

**Carried over unchanged:** `Devices` never empty, `DefaultDevice` never null, `Path` reports
what was bound to, `EmptyReason` explains silence, and `Load` throws on a stream it cannot read
on every machine.

**A sink that cannot open** - a device gone between enumeration and use,
`pa_stream_connect_playback` failing, `AudioQueueNewOutput` failing - does not throw. It becomes
the null sink and the context reports it, so `Path` carries the reason. This replaces today's
per-voice `Failure` string with one report per context, which is coarser and better: an
application hears about a dead device once, not once per sound.

**A sink that fails while rendering** - a failed `pa_stream_write`, a `VoiceError`, a non-zero
`AudioQueueEnqueueBuffer` - sets `SinkFailed` on the context, posts a `SinkLost` notification to
the UI thread, and **keeps rendering into the void**. `CurrentTime` must not freeze, because an
application that sequences sounds off it would hang, and a voice that would have finished still
finishes, because the absence of sound must not change the timing of what comes next - the same
reasoning that made the null device clock-driven rather than instant in `AUDIO.md` section 4.

**A throwing `Process`** is caught per node per quantum; the node's outputs are silenced, it is
removed from the following quanta, and one notification naming the node and the exception is
posted. The context keeps running. A `try` that never throws costs nothing on a modern runtime,
and the alternative - one bad worklet taking down all audio - is worse than the exception. A
node that *hangs* cannot be contained, and D17 says so rather than implying otherwise.

**Programmer errors throw**, and each is named where it is decided: an out-of-range port or a
cycle without a delay (D12), an out-of-order or overflowing automation event or an undefined
exponential ramp (D11), a worklet func that returns null (D17), a disposed node (D10), a
connection between two contexts (D12). **Corrected during stage 0:** the out-of-order refusal applies
to events an application *schedules*, and not to an assignment to `AudioParam.Value`, which inserts
at the current time and is therefore earlier than anything scheduled for the future. D11 requires
that assignment to change where a pending ramp starts rather than be refused, so the two rules only
agree if the assignment is allowed to land in the middle of the list - which it is. This is not in tension with "nothing throws for the
absence of audio": that rule is about machines and devices, and these are all mistakes a throwing
call site debugs in seconds. `AUDIO.md`'s existing precedent is `Load` throwing on a bad stream
everywhere.

**Nothing ever throws from the render thread.** Everything it catches becomes a notification
posted to the UI thread, and the notification path is itself inside a `try` whose only possible
action is to set a flag, because an exception escaping the render thread would stop the sink and
take the feature down.

### D20. Offline rendering is the same graph with a different driver

One renderer, two drivers:

```csharp
internal sealed class GraphRenderer          { void RenderQuantum(...); }   // nodes, order, params, pool
internal sealed class RealtimeDriver : ...   { /* one thread and one sink */ }
internal sealed class OfflineDriver  : ...   { /* a loop, no sink, no thread */ }
```

`OfflineAudioContext(channels, length, sampleRate).StartRenderingAsync()` runs `OfflineDriver`
and returns a `Task<AudioBuffer>` that completes with exactly `length` frames rounded up to whole
quanta. No sink, no thread of its own and no clock - it is a loop over `RenderQuantum`.

**It returns a Task for the same reason D7's three do, and more strongly**: an hour of audio takes
minutes to render, so a synchronous `StartRendering` would block the caller for a length nobody
controls. Where determinism matters the synchronous loop is still available, because it is the
internal `RenderQuantum` that a test steps (D21) - the public surface is the one that must not
block, and the test-facing surface is the one that must be steppable.

The important property is that it is the same `GraphRenderer`, so a node that renders offline
renders in realtime and a bug found offline is the real bug. That is what makes the whole
testing story work (D21), and it is worth the small cost of splitting the driver out.

**Why exactly `length` frames, with no silence detection:** the spec's offline render is a fixed
length, and a "stop when the tail has decayed" rule would make the result depend on every node's
tail constant, so a golden-PCM test would pin an implementation detail rather than the
behaviour. `TailTime` keeps its real job, retiring a disconnected node (D9).

`OfflineAudioContext.Suspend(when)` and `ResumeAsync()` - the spec's offline suspension, which
exists so a test can mutate the graph mid-render - are **not** in stage 1, because `RenderQuantum`
is already the seam a test uses to step the graph by hand and a public duplicate of it has no
other use. `Open`.

### D21. Deterministic tests: a manual sink, golden PCM, and no sleeps

`TESTING-RUNBOOK.md`'s rule is that a test must not depend on how fast the runner is, it names
`Thread.Sleep`, `Task.Delay`, `Thread.SpinWait` and a wall clock in a condition, and
`TestTimeRuleTests` fails the build on them under all of `tests/`. A realtime engine is the most
likely place anyone writes one, so the plan is explicit about how each test avoids needing to:

- **Rendering is stepped, never waited for.** `GraphRenderer.RenderQuantum` is what a test calls
  when it wants one quantum at a time in the middle of a scenario, which is why D20 keeps that
  seam internal and synchronous even though the public `StartRenderingAsync` is a `Task`. A test
  that wants a whole offline render calls the same loop synchronously; nothing in any test awaits
  audio and nothing waits for it.
- **The sink is manual, and now needs no synchronisation primitive at all.** A new `RecordingSink`
  implements `IPlatformSink`: `TryWrite` appends the block and returns **true**, so a test pumps a
  context with no async machinery anywhere in the path. A second variant returns false once and
  hands back a `WriteAsync` whose `ValueTask` **the test completes**, which is more deterministic
  than any `ManualResetEventSlim` and stays inside the runbook's allowed signalling: the test owns
  the completion, so the order of the test is the order of the assertions. That is how "the driver
  suspended" and "no block is reused before it was released" are asserted.
- **`RecordingPlatform` keeps its device half and loses its voice half.** `Enumerate`, `Path`
  and `EmptyReason` stay exactly as they are and answer the questions `AudioEngine` still asks;
  `Voices` and `RecordingVoice` become `Sinks` and `RecordingSink`.
- **A realtime context under test is pumped.** An internal constructor takes a sink and a driver
  step, so a test of the realtime path calls `Pump(344)` for one second at 44.1 kHz and asserts
  on the recorded blocks. Whether the pump runs a thread or the caller is the constructor's
  choice, and the tests choose the caller.
- **The null sink is compared, not waited on.** Its pacing is the one thing that has to involve
  real waiting, and the tests do not exercise it - they pump a `RecordingSink` instead. The
  property that matters, "a silent machine finishes a voice when a real one would", is asserted
  as a **frame count**: the frame at which the source ended on the null sink equals the frame at
  which the same clip's source ends on the recording sink. Exact, and nothing sleeps.

**How a node is verified**, in the order that covers the most nodes per unit of test:

1. **Golden PCM** where the maths is exactly reproducible: `GainNode`, `ConstantSourceNode`,
   `ChannelSplitterNode`, `ChannelMergerNode`, `StereoPannerNode` at the extremes and the
   centre, an oscillator at `rate/4` whose samples are `0, 1, 0, -1` and therefore exactly
   representable, `AudioBufferSourceNode` at rate 1, and the fan-in sum. Exact where the signal
   is integer-valued, and `abs(delta) <= 1e-6f` otherwise, so the tolerance never hides a real
   error.
2. **Impulse responses** where a chain is linear: a unit impulse through a biquad, asserting the
   first few outputs against the recursion the coefficients imply, plus DC gain and the gain at
   the centre frequency. That tests the coefficients, which is where a typo lives, without a
   spectrum.
3. **Analytic invariants** where an exact answer is impractical: `WaveShaperNode` applies its
   curve exactly and preserves odd symmetry at `none`; `DynamicsCompressorNode` is monotone, has
   its knee at the threshold, leaves anything below it alone and attenuates above it;
   `ConvolverNode` convolving an impulse returns the impulse response exactly, at any length;
   `DelayNode` places an impulse exactly `n` samples later for an integral `n` and within one
   sample for a fractional one.
4. **Spectral comparison only where nothing else works**: an oscillator's fundamental is in the
   expected bin and a `PeriodicWave`'s harmonics match its coefficients, and a biquad's
   magnitude response matches the analytic response within 0.5 dB at a handful of frequencies.
   This uses the FFT from D16, so no second transform is written for tests.

Two rules keep those honest. Prefer signals whose correct answer is exactly representable, so an
assertion can be exact rather than generously tolerant. And never assert on a duration or a
rate: both are wall-clock measurements wearing a domain vocabulary, and they are what the
runbook's scanner cannot see.

**What no test does:** open a device, use a real `AudioContext` on a real sink, or assert on how
long anything took. Device behaviour is checked the way `AUDIO.md` section 7 already checks it -
by a human on the demo page, recorded on a harness - plus the demo's new graph page.

The tests that change with the port: `AudioEngineTests`' voice assertions become sink assertions
plus PCM assertions, the null-timeline tests become null-sink frame-count tests,
`WavAudioClipReaderTests` assert float planes instead of int16 bytes, and `ManualTimerBackend`
in `TestSupport.cs` goes with `NullTimeline`.

### D22. Behaviour that changes, recorded against `AUDIO.md`

The instruction is that `AUDIO.md` describes behaviour that must not silently change, so this is
the list of what does, and why. None of it is silent: each row is an edit that lands with the
code that earns it.

| `AUDIO.md` | After the port | Why |
|---|---|---|
| §1 "Not in this feature, and not planned on the strength of it: ... a mixing graph or any DSP" | the mixing graph and the DSP are the feature | this document |
| §2 "Mixing and resampling" column | unchanged in effect, different in place: the sink resamples the context's rate to the device's, and the *graph* mixes nodes | the platform's resampling is still what converts; what changed is that the package now mixes its own voices |
| §3 "Nothing calls the application on the audio thread" | unchanged, and stronger: no handler is reachable from the render thread at all, including a worklet's | D17, D19 |
| §3 "a paused voice is frozen at a stored position" | unchanged for `Position`; the *audio* is stopped and recreated with a 5 ms gain fade rather than suspended | D2 |
| §3 "A voice belongs to the device it started on ... it does not migrate" | unchanged: a voice belongs to its context, and a context belongs to its device | D7 |
| §3 "the position is computed, never accumulated" | unchanged for `Voice.Position`, and deliberately not applied to `AudioContext.CurrentTime`, which is accumulated frames | D8 |
| §4 "It never produces samples. Voices on it advance a timeline; nothing is mixed and nothing is written, so it costs a timer per engine rather than a thread per device" | **changed**: the null sink really renders and discards, so a silent machine costs a render thread per context - and in exchange the null device is the same code as every other device and a graph behaves identically on it | D4, D7 |
| §4 "It is clock-driven, not instant" | unchanged, and now true for the right reason: the graph renders at the rate the sink is paced to | D8 |
| §5 "Per-voice effects, panning ... not offered anywhere" | offered, and portable, which is the condition that sentence sets | D13 |
| §6 "One voice is one stream ... it is why there is no mixer in this package" | **deleted**: there is a mixer and it is in `common/`; there is one stream per *device*, not per voice | D3, D13 |
| §6 "Clips are 16-bit signed PCM ... no conversion happens twice" | **changed**: clips are float32 planes and the sink takes float32, so nothing is converted twice - nothing is converted at all between the decoder and the mixer | D5 |
| §6 "The silent device runs on one timer" | **deleted** with `NullTimeline` | D8 |
| §6 "`Vortice.XAudio2` is Windows-only in two senses" | unchanged: still the one package dependency and still scoped to the Windows target | - |
| §7 "A virtual device driven by the test clock" | kept in spirit and replaced in mechanism: the null device is now driven by a pumped sink and asserted on frame counts rather than on a timer interval | D21 |
| §7 "No CI job opens a device" | unchanged | D21 |
| §8 "Clips are normalised to 16-bit PCM on load" | superseded by "clips are normalised to float32 planes on load", for the same stated reason with a different answer | D5 |
| §8 "No third-party audio library" | unchanged | D13 |
| §8 "Position computed from a clock" | unchanged for `Voice.Position`; recorded as not applying to the context's clock, which is a different question | D8 |
| §8 "No hotplug events in v1" | unchanged | - |
| §10 "Latency is not a goal and will not be one" | unchanged, and now quantified: one sink block, 5.8 ms at the default | D6 |

**Is the public surface source-compatible?** Yes, and nothing has to break. `AddAudio()`,
`IAudioEngine`, `AudioDeviceInfo`, `AudioClip` and `Voice` keep every member they have, because
everything the port replaces is internal: `IPlatformAudio`, `IPlatformVoice`, `PlatformDevice`,
`NullTimeline`, `AudioEngine` and `AudioClip.Samples` are all `internal`, and
`InternalsVisibleTo` reaches the suite and nothing else. What an existing caller sees is the
same types behaving as `AUDIO.md` describes, with two exceptions that a careful application
could notice and both recorded above: `Pause` now fades over 5 ms and resumes at a quantum
boundary rather than at a platform sample, and a `Voice` on a failed device reports `IsLost` at
the same moment as every other `Voice` on that device, where before each found out when its own
stream failed. The first is a 2.9 ms position difference and an inaudible ramp; the second is
more correct than what it replaces.

### Rejected, in one table

Everything argued against, and the one-line reason, so a reviewer can see the roads not taken
without reading the decisions again.

| Rejected | Why |
|---|---|
| A callback-driven sink where the platform's completion callback renders the next block | graph code on a thread we do not own, no equivalent on PulseAudio, and offline rendering becomes a special case (D4) |
| A `ThreadPool` driver that lets the driver's `await` complete wherever it lands | the continuation moves the graph off its thread, then pool starvation against a 2.7 to 5.8 ms deadline, no realtime priority on a shared thread, and a continuation allocated per block (D4) |
| A blocking `void Write` on the sink, with the driver parking a thread in it | a blocked write cannot be cancelled, so `CloseAsync` inherits an unbounded wait, and every future shared-thread design needs the sink rewritten first (D3, D4) |
| Copy-on-write graph snapshots instead of a command ring | changes node identity, so every node's state would have to live outside the snapshot (D10) |
| A lock guarding the graph between the UI thread and the renderer | the render thread would contend for it, which is the one thing the contract forbids (D10) |
| `context.Suspend()` to implement `Voice.Pause()` | pauses every other voice on the device, which is a behaviour change for any application with two sounds (D2) |
| A non-spec `SourceNode.Pause()` | a platform-shaped member on the first node, and the end of the claim that this API is Web Audio shaped (D2) |
| Ramping `Voice.Volume` silently | it is a step today and `AUDIO.md` says so; smoothing it would be a lie about assignment (D2) |
| Keeping the clip path alongside the graph | two implementations of volume, loop and end detection, one of them untested by the other (D2) |
| A separate `Kolvir.Feature.AudioGraph` package | two packages describing one device and one set of contexts (D1) |
| Muting a cycle at render time instead of refusing it on `Connect` | a silently muted graph is the least debuggable failure in the feature (D12) |
| XAudio2 submix voices and XAPO effects | Windows-only semantics, and a graph that sounds different by platform (D13) |
| Setting MXCSR flush-to-zero for denormals | per-thread SSE state with no portable managed API, and a process-wide policy from a thread we merely own (D18) |
| A source scanner instead of a runtime allocation guard | an allocation is not a syntactic thing; a scanner would miss most of them or forbid ordinary C# (D18) |
| An `AudioWorklet` type with `AddModule(name, factory)` and a per-context registry | there is nothing to load and nothing to name: the processor is an ordinary object, so the type would have no members and the name would be a string that can be misspelled (D17) |
| A message port on worklets | it imitates a realm boundary this library does not have - the processor shares the heap with the UI thread, and the two journeys the port covered are the command ring and `BeginInvoke` (D17) |
| Taking an `AudioProcessor` instance rather than a func that builds one | it needs an ownership check to stop two nodes sharing filter state, and it pushes a caller who wants two nodes onto a local func anyway - sharing becomes unrepresentable instead of detected (D17) |
| A static `ParameterDescriptors` read before an instance exists | it was load-bearing for a name resolving to a type; with a func that is called exactly once there is always an instance, so the property is an instance member and is frozen at construction (D17) |
| Silence detection to end an offline render | makes the result depend on every node's tail constant (D20) |
| Synchronous `Resume`/`Suspend`/`Close`, with a note that the join is only one sink block | one sink block is the expected case, not a bound: `Close` joins a thread parked in a blocking `Write`, and `Resume` opens a device on the caller's thread - an unbounded UI stall for a completion signal (D7) |
| A `Task`-returning method that does the blocking before it returns | `await` would change nothing and the shape would lie about what it is for; the open moves to the render thread and the join to a pool thread, so the Task is a completion signal rather than an offload (D7) |
| Native 3D audio and `PannerNode` | see `Non-goals` |

## The node inventory

The briefing asks, for each node, where Web Audio semantics do not map onto a native toolkit
node cleanly. The honest answer needs one correction to the question: **there is no native
toolkit node to map onto.** XAudio2 has submix voices and effects, AudioQueue has nothing, and
PulseAudio has nothing; D13 rules the one native option out. So the interesting column is not
"what does the platform think" but "what does the spec insist on that a portable implementation
can only do approximately, expensively, or not at all" - and for most nodes the answer is
"nothing", which is the good news this inventory turns on.

| Node | In / out | What it is | What is genuinely hard |
|---|---|---|---|
| `AudioDestinationNode` | 1 / 0 | The context's output: sums its input, interleaves, clamps, writes the sink block | It is where the device leaks into the graph: `MaxChannelCount` is the device's, and a context rate the device will not take relies entirely on the platform's resampler, whose quality is not ours |
| `GainNode` | 1 / 1 | Multiply by a-rate `Gain` | Nothing, except that a fan-in sum above 1.0 is legal and must not be clamped here (D5) |
| `OscillatorNode` | 0 / 1 | Sine, square, sawtooth, triangle, or a `PeriodicWave`; a-rate `Frequency` and `Detune` | Band-limiting. A naive sawtooth aliases audibly at 220 Hz, and it is the first thing anyone will try. PolyBLEP for square and sawtooth, additive from the wave table for `PeriodicWave` |
| `AudioBufferSourceNode` | 0 / 1 | Plays an `AudioBuffer`: `Loop`, `LoopStart`/`LoopEnd`, a-rate `PlaybackRate` and `Detune`, `Start(when, offset, duration)`, `Stop(when)` | Resampling quality (linear interpolation in stage 1, `Open`); the exact loop behaviour when `LoopEnd` cuts a buffer mid-frame; and that `Start(when)` in the future makes this the one node whose silence is real scheduling rather than an absence |
| `ConstantSourceNode` | 0 / 1 | Emits `Offset` | Nothing. It exists to drive parameters and to be the simplest possible test fixture |
| `DelayNode` | 1 / 1 | A delay line of `MaxDelayTime` fixed at construction, a-rate `DelayTime` clamped to it | The feedback case is one quantum minimum whatever `DelayTime` says (D12); a fractional or a-rate delay needs interpolated reads; and `MaxDelayTime` is an allocation that cannot grow |
| `BiquadFilterNode` | 1 / 1 | Eight filter types; a-rate `Frequency`, `Detune`, `Q`, `Gain` | The coefficients, and how often they are recomputed - both below |
| `IIRFilterNode` | 1 / 1 | An arbitrary feed-forward/feed-back filter, coefficients fixed at construction, up to 20 each | Stability is the caller's problem and a browser will happily ring into a NaN. This plan detects a non-finite output, silences the node and reports it once, which is a divergence for a reason |
| `WaveShaperNode` | 1 / 1 | A transfer curve, linearly interpolated, with `Oversample` | Oversampling means resampling up, shaping and resampling down, and the spec prescribes no filter. `none` only in stage 1; `2x` and `4x` throw `NotSupportedException` rather than shipping a sound that differs from every browser's |
| `ConvolverNode` | 1 / 1 | Convolution with an impulse response, `Normalize` per the spec, mono, stereo and true-stereo matrixing | The heaviest node in the inventory, and the impulse length has no cap in the spec - see below |
| `DynamicsCompressorNode` | 1 / 1 | `Threshold`, `Knee`, `Ratio`, `Attack`, `Release`, a `Reduction` reading; k-rate parameters | The spec deliberately does not specify the algorithm, so "the same graph sounds the same as in a browser" is not available for this one node. It is the only node whose sound is ours rather than the spec's |
| `StereoPannerNode` | 1 / 1 | Equal-power pan, a-rate `Pan` | The spec's two laws - one for a mono input and one for a stereo input, with different behaviour at the extremes - are audibly wrong when they are confused, and only at the edges |
| `ChannelSplitterNode` | 1 / N | Splits a channel count into N mono outputs | It ignores `ChannelCount` and `ChannelCountMode` by spec (D12), so a splitter after a mono node has one live output and the rest are silent |
| `ChannelMergerNode` | N / 1 | Interleaves N mono inputs into one N-channel output | It ignores the same two properties, and an unconnected input contributes silence rather than being skipped, so the output is always N channels |
| `AnalyserNode` | 1 / 1 | A pass-through that exposes the last `FftSize` frames and their spectrum | Sizing the ring, and that its output must equal its input exactly - a meter that colours the sound is a bug (D16) |
| `AudioWorkletNode` | N / M | The application's own `AudioProcessor` | Everything in D17, of which the only one that cannot be fixed is that a hung processor hangs the render thread |

Three of those deserve more than a table cell.

**`BiquadFilterNode`.** The coefficients are the spec's, which are the Audio EQ Cookbook's, and
they are worth writing down because the two places they are usually got wrong are that `Q` is in
**decibels** for the low-pass and high-pass and **linear** for the rest, and that a peaking
filter normalises by `alpha/A` rather than by `alpha`.

```
A    = 10^(dBgain / 40)
w0   = 2*pi*f0 / Fs          f0 = Frequency * 2^(Detune / 1200)
cosw = cos(w0)               sinw = sin(w0)

lowpass, highpass                            Q is in decibels
    QdB   = 10^(Q / 20)
    alpha = sinw / (2 * QdB)
    lowpass   b0 = (1 - cosw)/2      b1 = 1 - cosw        b2 = (1 - cosw)/2
    highpass  b0 = (1 + cosw)/2      b1 = -(1 + cosw)     b2 = (1 + cosw)/2
    a0 = 1 + alpha                   a1 = -2*cosw         a2 = 1 - alpha

bandpass, notch, allpass, peaking            Q is linear
    alpha = sinw / (2 * Q)
    bandpass  b0 = alpha        b1 = 0          b2 = -alpha
    notch     b0 = 1            b1 = -2*cosw    b2 = 1
    allpass   b0 = 1 - alpha    b1 = -2*cosw    b2 = 1 + alpha
    peaking   b0 = 1 + alpha*A  b1 = -2*cosw    b2 = 1 - alpha*A
              a0 = 1 + alpha/A  a1 = -2*cosw    a2 = 1 - alpha/A
    bandpass, notch, allpass    a0 = 1 + alpha  a1 = -2*cosw  a2 = 1 - alpha

lowshelf, highshelf                          shelf slope S = 1
    alpha = sinw/2 * sqrt(2)
    beta  = 2 * sqrt(A) * alpha
    lowshelf   b0 = A*((A+1) - (A-1)*cosw + beta)     b1 = 2*A*((A-1) - (A+1)*cosw)
               b2 = A*((A+1) - (A-1)*cosw - beta)     a0 = (A+1) + (A-1)*cosw + beta
               a1 = -2*((A-1) + (A+1)*cosw)           a2 = (A+1) + (A-1)*cosw - beta
    highshelf  b0 = A*((A+1) + (A-1)*cosw + beta)     b1 = -2*A*((A-1) + (A+1)*cosw)
               b2 = A*((A+1) + (A-1)*cosw - beta)     a0 = (A+1) - (A-1)*cosw + beta
               a1 = 2*((A-1) - (A+1)*cosw)            a2 = (A+1) - (A-1)*cosw - beta

every coefficient is divided by a0, then
    y[n] = b0*x[n] + b1*x[n-1] + b2*x[n-2] - a1*y[n-1] - a2*y[n-2]
```

They are computed **once per quantum**, from the parameter values at the quantum's start, not
once per sample. Per-sample recomputation would be 128 pairs of transcendentals per node per
quantum for a difference nobody can hear, and no shipping implementation does it. That is a
documented choice rather than a spec reading, and it belongs in `AUDIO-GRAPH.md` as such.

**`ConvolverNode`.** Uniform partitioned convolution with a 128-frame partition, which is the
quantum itself. Two consequences worth designing around: partitioning at the quantum length
means **zero added latency**, because the output for block `n` can use the transform of block
`n` immediately; and memory is `partitions * 256 * 2 * sizeof(float)`, so a five-second impulse
response at 44.1 kHz is 1,724 partitions and about 3.5 MB per convolver. The spec sets no
maximum length, this plan sets one - ten seconds, refused beyond - because the alternative is a
package where a long impulse response is an out-of-memory report.

**`DynamicsCompressorNode`.** Because the spec leaves the algorithm open, this node ships a
documented curve: a soft knee centred on `Threshold` with width `Knee`, a gain-computer attack
and release in the standard one-pole form, and the makeup gain the spec's `Reduction` reading
implies. The test asserts its shape - monotone, knee at the threshold, nothing below it
changed - and not equality with any browser, because there is nothing to be equal to.

## Non-goals

Named so a reader knows these were decided against rather than forgotten.

- **`PannerNode` and `AudioListener`. No binaural audio.** HRTF panning needs a measured
  head-related impulse response set: an asset of a megabyte or more, with a licence, that makes
  a beep sound like it is behind your head. That is not a trade a UI-sound package should make.
  And `equalpower` 3D without HRTF does not earn the type: pan plus distance attenuation is
  `StereoPannerNode` and a `GainNode` driven by an `AudioParam`, which we ship, and doppler
  needs a moving listener this library has no concept of. So the node is refused rather than
  half-implemented, and the door is in `Open`.
- **`ScriptProcessorNode`.** Deprecated by the very specification that defines it. Its variable
  buffer size and its main-thread callback are the two properties that made it a glitch
  generator, and `AudioWorkletNode` exists because of them. An application that is porting one
  gets a clear refusal.
- **`MediaElementAudioSourceNode`, `MediaStreamAudioSourceNode`,
  `MediaStreamAudioDestinationNode`.** There is no media element and no capture device. A
  decoded clip is an `AudioBuffer`; decoding a URL or a live stream with seek is `AUDIO.md`
  section 1's "streaming music with seek", already out of scope, and unchanged by this plan.
- **Recording and capture.** Already refused in `AUDIO.md` section 1, and nothing here changes
  that.
- **MIDI.** Same.
- **A browser's worklet realm.** No source-text compilation, no stripped global scope, no
  separate thread, no sandbox. D17 says exactly what is and is not promised, and this entry
  exists so nobody asks for the rest.
- **An exclusive-mode or low-latency path.** `AUDIO.md` section 10 already says latency is not a
  goal, and `LatencyHint` is accepted and ignored rather than implemented.
- **Native effect nodes.** D13.
- **Hotplug events.** Unchanged from `AUDIO.md`: a snapshot list and `Refresh()`.
- **More than one resampling quality.** The graph resamples in one place, the buffer source, at
  one quality.

## Open

Genuinely undecided, each with what would settle it.

- **The automation cap's overflow behaviour.** 4096 events per parameter, refused loudly (D11).
  Whether a use case wants more, or wants eviction instead of refusal, is unanswerable until
  someone hits it.
- **`WaveShaperNode`'s oversampling.** `2x` and `4x` throw in stage 1 because the spec
  prescribes no filter. Whether a chosen filter is worth shipping is a question about porting
  fidelity that nothing here answers.
- **Whether an idle context closes its sink.** It would trade the latency of an open for not
  holding a device, and nobody has the number - how long idle, how much a device costs to hold -
  that would justify picking a timeout (D7).
- **`AudioBufferSourceNode`'s resampling quality.** Linear interpolation in stage 1; cubic
  Hermite is four taps and about ten lines. Whether it matters depends on whether anyone
  pitch-shifts a sound, which nobody has yet.
- **Whether `OfflineAudioContext.Suspend(when)` ships** (D20), given that `RenderQuantum`
  already lets a test step the graph.
- **What `SuspendAsync()` does to audio already written.** Today's decision is that it does not
  flush, so up to one block of already-written audio is still heard and `CurrentTime` stops at
  the last rendered quantum. "Stop the sink and drop the block" and "let the block play" are
  both defensible readings of what a user expects from a pause, and this plan does not claim
  either.
- **The render thread's priority.** A UI toolkit raising a native thread above normal is a
  policy decision with a process-wide footprint. Not decided, and today's PulseAudio writer
  thread runs at default priority.
- **Whether `PannerNode`'s non-HRTF subset ever arrives**, given that the reason for refusing it
  is the HRTF asset rather than the maths.
- **`DynamicsCompressorNode`'s curve against a particular browser.** Matching one would mean
  choosing one; the plan documents ours instead.

## Staging, and roughly how large

Each stage is independently useful and leaves the package in a state that ships, which is the
property that makes a project of this size safe to start. Sizes are the production code of that
stage, then the test code; they are estimates from the shape of the work and should be read as
"a few days" or "a few weeks", not as a promise about lines.

| # | Stage | What proves it | Size |
|---|---|---|---|
| 0 | The renderer: quantum, node slots, render order, the plane pool, the command ring, `AudioParam` and its timeline, `AudioBuffer`, `AudioContext` (suspended, realtime and offline drivers), `AudioDestinationNode`, `GainNode`, `ConstantSourceNode` | offline rendering of a gain and a constant matched against golden PCM; the allocation guard on every quantum; the automation timeline's eight cases | ~2,600 / ~1,200 |
| 1 | **The migration, atomic across all three halves.** `AudioBufferSourceNode` in full - `Loop`, `LoopStart`/`LoopEnd`, `PlaybackRate`/`Detune`, and the scheduling surface `Start(when, offset, duration)` and `Stop(when)`, without which `Pause`'s fade and `Resume`'s offset cannot be written (D2) - the three sinks, the facade over `Play`/`Start`/`Voice`, and the deletion of `IPlatformVoice`, `NullTimeline` and everything D3 lists. `AUDIO-GRAPH.md` lands here, because the API exists from here, and it repeats the vocabulary-and-spelling rule, since the specification is the document an application author actually reads | the existing audio suite passes on its new assertions; a clip plays through a `RecordingSink` with the right samples; the null sink and a recording sink finish the same clip at the same frame; a pause whose gain ramp is measured to reach zero *before* the source stops, rather than a pause that merely returns; `Devices`/`DefaultDevice`/`Path` invariants unchanged | ~2,900 / ~1,300, and ~950 deleted. The extra over the earlier estimate is the Linux half: `pa_stream` with a mainloop we drive, in place of one `pa_simple` call |
| 2 | The generators: `OscillatorNode` and `PeriodicWave` | an oscillator at `rate/4` is exact; a `PeriodicWave`'s harmonics match its coefficients; band-limiting is asserted as an absence of the aliased bin | ~600 / ~400 |
| 3 | The filters: `BiquadFilterNode` with all eight types, `IIRFilterNode`, `WaveShaperNode` (`none`), `DelayNode` | impulse responses against the coefficient recursion; DC gain and centre-frequency gain; a delay of `n` samples landing at `n` | ~1,100 / ~700 |
| 4 | Channels and level: `ChannelSplitterNode`, `ChannelMergerNode`, `StereoPannerNode`, `DynamicsCompressorNode` | every row of D12's mixing table; the panner's two laws at the extremes; the compressor's shape | ~600 / ~450 |
| 5 | The heavy DSP: `ConvolverNode` and `AnalyserNode`, with the shared FFT | convolving an impulse returns the impulse response; a spectrum's fundamental is in the right bin | ~900 / ~500 |
| 6 | `AudioWorkletNode<TProcessor>`: the processor base, the constructor that takes a func, the generic delegate it enqueues, descriptors read off the instance, the realtime guard extended to user code | a processor's `Process` runs on the render thread and not the UI thread; an enqueued delegate runs between quanta and not during one; a throwing processor is contained and reported; a func returning null throws and two nodes from one func get two processors; the allocation guard covers it | ~600 / ~400 |
| 7 | The demo's graph page, `AUDIO.md`'s revision per D22, and `DEVELOPER-GUIDE.md`'s Audio section | a human hears a filtered sawtooth, sees the analyser move, and drags a slider that is an automation ramp | ~200 / ~100, plus documentation |

Stage 1 is the one that changes behaviour on all three platforms at once, in a place no test can
hear: it is the large-bang of this plan, and the reason `Risks` puts the native sinks first.

**What stage 0 landed as.** The renderer, the three nodes, the parameter subsystem, the command ring
and the driver seam are in, with fifty-four tests in the feature's suite and no change to anything
the feature already did. Four things are worth knowing before stage 1 starts:

- **A context renders into the null sink.** `IAudioEngine.GetContext` is stage 1 and there is no
  platform sink yet, so `new AudioContext()` produces a graph that behaves perfectly and is silent.
  That is the documented null-device path rather than a placeholder, and stage 1 replaces the sink
  factory and nothing else.
- **`AudioQuantum` is pointer tables rather than spans of spans.** A span cannot hold a span, so the
  quantum carries per-port plane pointers and channel counts and hands out a `Span<float>` per
  access. That is also what keeps it expressible as an unmanaged ABI (risk 7).
- **The plane pool became a per-node arena** (D9, D7), for the reason recorded there.
- **`ParameterDescriptors` did not ship** (D9): it is the worklet's declaration and arrives with
  `AudioWorkletNode`.

**What stage 1 landed as, and the four places this document was optimistic.** The port is in: the
`AudioBufferSourceNode`, one sink per platform, `Voice` over the graph, and `IPlatformVoice` and
`NullTimeline` deleted. Four corrections to what was written above, each because the code found the
question the document did not ask:

- **The driver suspends by blocking its own thread on the sink's task, not by awaiting it.** The shape
  in D3 and D4 is the one that shipped - `if (!sink.TryWrite(block)) await sink.WriteAsync(...)` - but
  the continuation is kept on the audio thread by *being* that thread: the render loop calls
  `GetAwaiter().GetResult()` on the incomplete `ValueTask`. That is the custom awaiter's effect
  without the awaiter, and it is sound here for the same reason the awaiter would be: no continuation
  runs anywhere but where it started. The literal `await` arrives with the shared scheduler, where the
  driver becomes a pump over the union of the contexts' signals - the call site, not the contract.
- **`Voice.Resume` needs `CancelScheduledValues`, which D9's ordering rule made necessary rather than
  optional.** A pause schedules a ramp that ends five milliseconds later; resuming inside that window
  without cancelling it schedules an event before the last one, which the timeline refuses - correctly,
  and by design. The voice therefore cancels from `now` before it ramps back up. The refusal is right;
  what the plan missed is that a facade built on `AudioParam` would hit it in its second call.
- **`AudioBufferSourceNode.Ended` is an ordinary C# event, raised on the render thread after the
  quantum that ended the source.** D17's "nothing calls the application on the audio thread" is kept by
  the consumer instead: `Voice` posts its handlers through `Application.BeginInvoke`. The event is
  public because `Voice` needed it there, so its contract is written down in `AUDIO-GRAPH.md` - a
  handler that was not marshalled runs on the audio thread, and the way to get out is the same one
  every node has.
- **The null sink had to become paced.** "Renders into the null sink and is silent" (stage 0's note)
  is only true of a sink that accepts blocks at the rate a device would; an unpaced one lets the loop
  render as fast as the CPU allows, which turns a null device into a busy loop and makes the context's
  clock meaningless. It now waits one block per write when the context is realtime and never when it
  is a test's, which is what D8 assumed and had not said.
## Risks

Ordered by how likely each is to sink the work rather than by how alarming it sounds.

1. **The atomic migration of three native halves that CI cannot hear.** XAudio2's ring,
   AudioQueue's free list and - worst of the three - the PulseAudio `pa_stream` mainloop driven from
   our own thread are where a click or a dropout gets introduced, and no test opens a device (D21).
   The Linux half is the one to watch: it replaces one function call with a mainloop we poll and
   dispatch ourselves, and a mistake there is both easy to make and inaudible in CI. The mitigation
   is not a test that does not exist: it is that the *bookkeeping* is testable without a device - a
   fake sink that mimics each discipline proves no block is reused before it was released, no write
   is completed twice and none is submitted after a failure - plus the demo page and a manual
   runbook entry per platform. This is the one risk the plan cannot retire in CI, and it is why
   stage 1 is separate and first.
2. **Realtime safety is not enforceable in general.** One allocation or one lock in a hot loop
   is inaudible on a development machine and a dropout on a loaded one, and this runbook's
   scanner cannot see either. D18's guard catches allocations on the render thread and nothing
   catches the rest. The acceptance is explicit: the no-lock and no-block rules are review, not
   check.
3. **Scope.** Sixteen nodes, a parameter automation subsystem, a partitioned convolver, an FFT,
   three native sinks and a worklet system is a project, not a task. The mitigation is
   structural: every stage in the table ships, and stage 1 alone leaves the package strictly
   better than today - one implementation, fewer threads, less code - even if stages 5 and 6
   never land.
4. **Two clocks in one API.** `CurrentTime` is frames and `Voice.Position` is a clock estimate,
   and a caller who compares them on a stalled machine will find a difference and report it as a
   bug. D8's explanation has to be in `AUDIO.md` and in `AUDIO-GRAPH.md`, not only in this
   document.
5. **The null device changes class.** It stops being a timer and becomes a render thread. An
   application that asks for a context on a container with no sound now has a thread and a
   memcpy loop where it had a timer tick. Small, and on exactly the machines least likely to be
   watched.
6. **Convolver memory.** A long impulse response is megabytes per convolver, and the spec caps
   nothing. Mitigated by the ten-second cap, which is a policy this plan invents and should be
   reviewed as one.

7. **The GC can pause audio, and no discipline here prevents it.** A collection stops every
   thread, the render thread included. What starts one is *any* thread's allocation - the
   application's, the UI's, another library's - so D18's zero-allocation rule reduces how often
   a collection begins, and cannot stop one begun elsewhere from landing inside a block. A gen0
   collection of a few hundred microseconds inside a 5.8 ms block is a hitch before it is a
   failure. The levers available without leaving .NET are real but partial: client GC rather
   than server, `GCSettings.LatencyMode = SustainedLowLatency` to suppress blocking gen2
   collections, everything preallocated, and buffers that are not on the managed heap. **None of
   them prevent a gen0 collection started by another thread**, which is short but not free; if
   that is ever not good enough, the answer is a native render core with the managed layer
   above it.

   **Unusually for this list, the mitigation is cheap today and expensive later**, which is also
   why it sits last: nothing here is a risk this stage. The only question now is whether the
   public surface precludes the migration, and the internal seam does not - `IPlatformSink` is
   internal, so a native core can reshape it with no compatibility question attached, and its
   signature must never become the reason to refuse one. The properties below are what such a
   core would need, and every one of them is cheap to hold from the first commit:

   - **Buffer memory is native from the start** - `NativeMemory`, with `GetChannelData` returning
     a `Span<float>` over it, the plane pool included. This is the one that would be most
     expensive later, because a span over a managed array is a contract a consumer holds across
     calls; doing it now costs one allocation site (D15).
   - **A node's identity reduces to an integer handle.** The API may take `IAudioNode`, but the
     renderer keys a table by id, and no public member exposes the live adjacency of managed
     objects - no `node.Inputs` returning the real graph. A native core can hold an id table; it
     cannot hold managed references without a `GCHandle` per node.
   - **`AudioQuantum` stays blittable** - a channel count plus a per-plane pointer and length,
     with no managed collections inside - so it becomes an unmanaged ABI unchanged and travels
     as plain data.
   - **The per-quantum path needs no `Task`, closure or managed span.** Delegates at registration
     are fine; the call itself has to be adaptable to a function pointer, which is what
     `[UnmanagedCallersOnly]` requires, so `Process(in AudioQuantum)` keeps a blittable argument
     and nothing managed behind it.
   - **`AudioParam` timelines are flat arrays, not linked lists of objects**, so the same
     structure can move into native memory without being rewritten.
   - **No exception crosses the boundary.** That is D18's rule already; it is restated as an ABI
     requirement because a native core has no way to honour a managed `throw`.

   One consequence to settle while both decisions are open: `WriteAsync` needs a
   `ReadOnlyMemory<byte>` because a `Span` cannot cross an `await`, and memory over native
   storage only becomes `Memory<T>` through a `MemoryManager<byte>`. With the planes native from
   the first commit (D3, D5), the sink receives its block through a small internal
   `MemoryManager` over that block rather than by copying it into managed memory on every write -
   internal, so free to change, but written down so that the two decisions are found consistent
   instead of incompatible.

**One risk this plan carried earlier has been retired rather than softened.** An earlier revision
listed "`IsAotCompatible` and the worklet registry" here, on the ground that a named processor
resolved at run time was the one place AOT could refuse the design. D17 now takes the processor
instance at the constructor, so there is no name to resolve and **no dynamic lookup anywhere in
the graph** - the risk was removed by removing its cause, which is why it is recorded here rather
than deleted quietly.

## What this must not preclude

Nothing here is work, and none of it is a decision. It is a short list of things that are cheap
today and structural later, recorded because a video feature - displaying video files in the UI -
will need A/V sync against this API and will find them expensive to retrofit. Insurance, not scope.

1. **A query for the audible position.** `CurrentTime` counts *rendered* frames, and the sample
   being computed now is heard one output latency later. A video slaved naively to `CurrentTime`
   shows every frame early by the sink plus the device - typically 20 to 120 ms. The shape is
   `getOutputTimestamp`: the context time audible *now*, paired with a monotonic timestamp of that
   reading, refreshed once per block and cheap to read from the UI thread. Nothing else in the
   design opposes it; it simply has to exist before anything is written against the clock.
2. **`OutputLatency` always has a value.** D7 already says so, and this is the reason: aligning a
   seek against a latency that is often null leaves the caller nothing to subtract. The
   measured-versus-estimated flag is what makes an estimate usable rather than a guess.
3. **Re-anchor against the monotonic clock periodically.** An audio device runs tens of parts per
   million fast or slow against the system clock - under a second across a two-hour film, but
   accumulating lip-sync error rather than a constant offset. So the contract a video layer should
   rely on is "re-anchor", never "remember one offset from the start", and item 1 is how it
   re-anchors.
4. **Reserve a streaming-source seam.** `AudioBufferSourceNode` needs the whole buffer in memory,
   and a video's audio track is demuxed incrementally. `Non-goals` refuses
   `MediaStreamAudioSourceNode` and should keep doing so - there is no capture device and no media
   element - but the *capability* that name points at is exactly what video needs: a bounded
   lock-free ring of float blocks the demuxer fills, an underrun counter rather than a stall, and
   an atomic reposition for a seek. Nothing in this design makes that impossible later, and
   nothing should start to: a source is a node with an output, and a ring feeding `Process` is a
   source.
5. **Media position belongs to the video layer.** The audio context exposes a clock, never a
   position. If the graph ever owned "where in the film are we", then pause, seek and sink loss
   would each require the audio engine to know what a movie is.
6. **Three things already help, and need nothing added.** Sample-accurate `Start(when, offset)` in
   stage 1 is how a seek aligns a frame to audio rather than to a byte. `ChannelInterpretation`'s
   down-mix is what a 5.1 track needs on a stereo device. And `OfflineAudioContext` is quietly the
   export path: faster-than-realtime rendering plus a frame extractor is what muxing a file needs,
   at no extra cost.
