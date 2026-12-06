# The audio graph

The processing graph `Kolvir.Feature.Audio` renders through: an `AudioContext`, nodes connected into
a graph, and `AudioParam` timelines that move while it runs. The API is the JavaScript Web Audio
API's, in its own vocabulary and in C#'s spelling. The plan behind it, including what is deliberately
not implemented yet, is [AUDIO-GRAPH-PLAN.md](AUDIO-GRAPH-PLAN.md); the clip API that sits on top of
it is [AUDIO.md](AUDIO.md).

## 1. The naming rule

Two rules, and neither is a matter of taste:

- **The vocabulary is Web Audio's.** `AudioContext`, `IAudioNode`, `AudioParam`, render quantum, tail
  time, a-rate and k-rate, `SetValueAtTime`, `LinearRampToValueAtTime`. Someone who knows the browser
  API should be able to read this one without a glossary, and the MDN page they already know is the
  specification for the arithmetic.
- **The spelling is C#'s.** Types, methods, properties and events are `PascalCase`; interfaces take
  `I`; parameters and locals are `camelCase`. So it is `IAudioNode.Connect(destination, output, input)`
  and `source.Start(when, offset, duration)`, not `connect` and `start`.

Two differences from the browser are deliberate and are not spelling:

- **Events follow this library's convention**, `AddXHandler`-shaped members over `on*` properties:
  `AudioBufferSourceNode` raises `Ended`.
- **A name is only present when the thing behind it is.** Where the browser has a member this library
  has no concept for, it is absent rather than stubbed - see section 7.

## 2. A graph, at its smallest

```csharp
using var context = new AudioContext();                    // 44.1 kHz, stereo by default

var seed = new ConstantSourceNode(context) { Offset = { Value = 0.25f } };
seed.Start();
var gain = new GainNode(context) { Gain = { Value = 0.5f } };

seed.Connect(gain).Connect(context.Destination);
gain.Gain.LinearRampToValueAtTime(0f, context.CurrentTime + 0.5);

await context.ResumeAsync();
```

`AudioContext` renders on its own thread at its own rate; nodes are connected on the UI thread and
the change reaches the renderer through a command ring, so connecting a node never waits for a
quantum.

## 3. `AudioContext`

| Member | Notes |
|---|---|
| `SampleRate` | The rate the graph renders at, fixed at construction. |
| `ChannelCount` | The destination's channel count, 1 or 2. |
| `CurrentTime` | Accumulated rendered frames over the sample rate. It is the clock automation is scheduled against. |
| `State` | `Suspended`, `Running` or `Closed`. |
| `ResumeAsync()`, `SuspendAsync()`, `CloseAsync()` | The three transitions. Resuming opens the sink; suspending parks the thread without closing the device; closing joins it. |
| `BaseLatency`, `OutputLatency` | One block, and what the device measured plus one block. The second is marked as an estimate where the platform cannot measure it. |
| `Destination` | The `AudioDestinationNode` everything is heard through. |
| `CreateBuffer(channels, length, rate)` | Allocates an `AudioBuffer`. |
| `Path` | What the context is rendering into, or why it is rendering into silence. |

**A context renders into silence rather than failing.** No device, a device that went away, a missing
`libpulse`: in every case the graph keeps its clock and its timing and only the sound is gone, and
`Path` says why. That is the same rule as `AUDIO.md` section 4, applied to a stream that fails
mid-run instead of only at startup.

**`Pause` is not `SuspendAsync`.** A suspended context is suspended for the whole device, every voice
with it. `Voice.Pause` is a 5 ms gain fade and a scheduled stop, which is a property of one voice.

## 4. `OfflineAudioContext`

```csharp
var offline = new OfflineAudioContext(numberOfChannels: 1, length: 44_100, sampleRate: 44_100);
var source = new AudioBufferSourceNode(offline, buffer);
source.Connect(offline.Destination);
source.Start();

AudioBuffer rendered = await offline.StartRenderingAsync();
```

It renders the same graph through the same renderer with no thread, no sink and no clock: the
driver asks for quanta until the requested length is reached. That is what makes a golden-PCM test
possible - the same nodes, the same automation, the same arithmetic as a realtime context, compared
sample by sample in a test that neither sleeps nor races anything.

## 5. Nodes

Every node implements `IAudioNode`:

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
```

`Connect` fans out - one output to many destinations - and many sources may connect to one input,
where they are summed. `Disconnect` with no arguments removes everything from that node; with a
destination, everything to it; the narrower forms remove one edge. A cycle is refused on `Connect`
unless it passes through a delay, which is the one shape Web Audio permits because a `DelayNode`
breaks the algebra.

A `ChannelCountMode` of `Max` takes the widest input, `ClampedMax` the destination's limit, and
`Explicit` the node's own `ChannelCount`. Mixing uses the spec's matrices, so up-mixing mono to
stereo is the same arithmetic here as in a browser.

A node with no input has no width to take, so a source is mono unless its content decides otherwise:
`AudioBufferSourceNode`'s output port is as wide as its buffer and `StreamSourceNode`'s as wide as
its decoder's format, both stated with `FixedOutputChannels` - the same mechanism the splitter, the
merger and the panner use to insist on a port count. That matters because the destination is where a
one-channel input is spread across every speaker: a stereo source that reported one channel would
arrive as a single plane, and the graph would play mono without anything being wrong downstream.

### Implemented

| Node | What it is |
|---|---|
| `AudioDestinationNode` | The end of the graph and the source of the device's block. |
| `GainNode` | One a-rate `AudioParam` multiplying its input: volume, fades, and the envelope of a `Voice`. |
| `ConstantSourceNode` | A constant offset with an a-rate `AudioParam`, so a parameter can be driven by a signal. `Start(when)` and `Stop(when)` are scheduled like any other source's, and it is the fixture every DSP test is built on. |
| `AudioBufferSourceNode` | Plays an `AudioBuffer` once or in a loop, with `PlaybackRate` and `Detune` as a-rate parameters and `Start(when, offset, duration)` / `Stop(when)` scheduling. Raises `Ended`. |
| `StreamSourceNode` | Plays an `IAudioStreamDecoder` - a sound decoded as it plays. A bounded ring of interleaved frames, a dedicated feeder thread that starts on play, the same interpolation `AudioBufferSourceNode` applies, and `Start(when)`/`Stop(when)`/`Pause`/`Resume`/`Seek`. Looping is a wrap of that ring rather than a native repeat, and `Loops` is live: the feeder reads it before every pass, so it can be turned on or off while the sound plays, and a wrap starts while the tail of the pass it replaces is still buffered. `FramesPlayed`, `Underruns` and `IsBuffering` are polled; `Ended` is raised on the render thread exactly as the buffer source raises it, for the end of the input. A decode failure is `Faulted` with the decoder's message rather than an end. |
| `OscillatorNode` and `PeriodicWave` | Sine, square, sawtooth, triangle or a custom wave, from band-limited tables. `Frequency` and `Detune` are a-rate. |
| `DelayNode` | A delay line whose maximum length is fixed at construction; the only node that can make a cycle legal. |
| `BiquadFilterNode` | Eight responses from the specification's coefficients. `GetFrequencyResponse` reads the filter out on the caller's thread. |
| `IIRFilterNode` | Up to twenty taps each way; an unstable filter is silenced and reported instead of spreading NaN. |
| `WaveShaperNode` | A transfer curve, interpolated. `Oversample` is `None` only, and the other two throw. |
| `StereoPannerNode` | Equal-power panning, with the specification's two laws: one for a mono input, one for a stereo one. |
| `ChannelSplitterNode` / `ChannelMergerNode` | The routing pair. Both ignore `ChannelCountMode` and `ChannelCount`, because their width is their port count. |
| `DynamicsCompressorNode` | Threshold, knee, ratio, attack and release, with `Reduction` readable. The one node whose sound is ours rather than the specification's. |
| `ConvolverNode` | Partitioned convolution with an impulse response, up to ten seconds. Zero added latency, because the partition is the quantum. |
| `AnalyserNode` | A pass-through that keeps the last `FftSize` frames and transforms them when a meter asks, on the asking thread. |
| `AudioWorkletNode<TProcessor>` | The application's own `AudioProcessor`, hosted in the graph: a func that builds it, the parameters it declares, and `Enqueue` to reach it between quanta. |

A clip is playback through `StreamSourceNode`: `Voice` is one of those and a `GainNode`, and every
clip behaviour - the position, the seek, and a loop that wraps a stream - is the node's. A
`AudioBufferSourceNode` remains a graph primitive for content that is already in memory, which is what
the zero-input `AudioWorkletNode` path and any synthetic buffer use; a clip never is one.

A `StereoPannerNode` pans by equal power, so a mono signal panned centre arrives at -3 dB in each
channel rather than at full level in both. That is the specification's arithmetic and not a defect, but
it means a pan is not free next to a fan-in: two sources summed into one input arrive at full level,
while the same two panned centre arrive 3 dB down. Read `Pan` as routing, not as level - a `GainNode`
is what changes level.

**`Ended` is raised on the render thread**, after the quantum that reached the end of the buffer - so a
handler that touches a control is a bug, and the way out is the same `Application.BeginInvoke` every
other cross-thread notification uses. `Voice.AddFinishedHandler` is that pattern: it subscribes to
`Ended` and posts.

### Writing your own node

```csharp
public sealed class TremoloNode : AudioProcessor
{
    private static readonly AudioParamDescriptor[] Declared = [new("depth", 0.5f, 0f, 1f, AudioParamAutomationRate.ARate)];

    private IReadOnlyList<AudioParam> _parameters = [];

    public override ReadOnlySpan<AudioParamDescriptor> ParameterDescriptors => Declared;

    public override void BindParameters(IReadOnlyList<AudioParam> parameters) => _parameters = parameters;

    public override TimeSpan TailTime => TimeSpan.Zero;

    public override void Process(in AudioQuantum quantum)
    {
        var input = quantum.GetInput(0, 0);
        var output = quantum.GetOutput(0, 0);
        var depth = _parameters[0].QuantumValues;

        for (int frame = 0; frame < quantum.Frames; frame++)
        {
            output[frame] = input[frame] * (1f - (depth[frame] * ((frame & 64) == 0 ? 1f : 0f)));
        }
    }
}

var tremolo = new AudioWorkletNode<TremoloNode>(context, static () => new TremoloNode());
tremolo.Parameters[0].LinearRampToValueAtTime(0.2f, context.CurrentTime + 1);
```

**`AudioParamDescriptor`s come off an instance and become `AudioParam`s once.** The set is read at
construction, and each descriptor becomes a parameter with its default, its range and its rate;
`BindParameters` hands that list to the processor, so the a-rate curve is readable per frame through
`AudioParam.QuantumValues`. A processor with no parameters declares none and overrides nothing.

**Reaching the processor while it renders** is `Enqueue`, which the render thread performs at a
quantum boundary and never during one:

```csharp
tremolo.Enqueue(static processor => processor.Reset());
```

There is no message port and no `AddModule`. A browser needs both to cross a realm its worklet does
not share; here the processor is an ordinary object on this heap, so configuration is a command and
notification is `Application.BeginInvoke`. Anything continuously valued belongs on a parameter, which
is sample-accurate where a command is only as smooth as the boundaries are frequent.

**The rules a processor lives by**, and they are the contract rather than advice:

- **Allocate nothing.** `Process` runs on the render thread, where a collection would pause audio mid
  quantum. The renderer checks this in debug builds and fails the test that does it.
- **Do not touch the UI thread.** No locks, no controls, no `Application` calls. The way out is a
  `Post` to the UI thread, which the sources use for `Ended`.
- **Do not throw.** A processor that throws is silenced and removed from the graph; the renderer
  survives it because the alternative is one bad node taking the whole device down.
- **Read `TailTime` honestly.** It is how long the node rings on after its input stops, and it is what
  decides when a node is finished rather than drained.

## 6. `AudioParam`

```csharp
gain.Gain.Value = 0.5f;                                    // immediate
gain.Gain.SetValueAtTime(0.5f, context.CurrentTime);        // a step at a time
gain.Gain.LinearRampToValueAtTime(0f, now + 0.5);           // a ramp to a time
gain.Gain.ExponentialRampToValueAtTime(0.001f, now + 1);    // a ramp that cannot cross zero
gain.Gain.SetTargetAtTime(0f, now, timeConstant: 0.1);      // a decay towards a value
gain.Gain.SetValueCurveAtTime([0f, 1f, 0f], now, 0.25);     // a sampled shape
gain.Gain.CancelScheduledValues(now);
gain.Gain.CancelAndHoldAtTime(now);
```

A parameter is a value plus a timeline. `Value` is an *assignment*: it takes effect at once and is
where a later scheduled ramp starts. The `Schedule` methods insert events in time order, and an event
earlier than the last one an application scheduled is refused rather than quietly sorted, because an
event in the past is nearly always a mistake about which clock it is on - a `Value` assignment is the
one exception, and it is the one that has to be.

**a-rate and k-rate.** An a-rate parameter is evaluated per frame, so its automation is sample
accurate. A k-rate parameter is evaluated once per quantum, which is what a filter's `Q` wants. A
parameter with no events is a constant and costs nothing per frame.

## 7. What is not here

Every node the inventory listed exists. What is absent is absent on purpose:

- **`PannerNode` with HRTF** is a research-grade lift rather than a member, and a binaural pan
  nobody has measured is worse than a stereo one that is right.
- **`MediaElementAudioSourceNode` and `MediaStreamAudioSourceNode`** have no analogue here: there is
  no media element and no capture device to be a source.
- **`ScriptProcessorNode`**, which the specification deprecated in favour of the worklet.
- **`WaveShaperNode.Oversample`** is `None` only, and the other two throw where they are set: the
  specification prescribes no filter for the resampling, so no two browsers agree.

No member exists for a thing this library cannot do. A method that throws `NotSupportedException`
would read as a platform limitation, which is the one reading that would be wrong - which is why
oversampling throws at the property that asked for it rather than at a render.
