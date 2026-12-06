# Audio

A cross-platform way to play sound: load a clip, play it, stop it, and know where it is in its own
duration. It is the audio counterpart of `Image` - the same shape of object, the same clock rule, the
same ownership rule - with a device underneath where the picture had a drawing surface.

Scope started small - **UI sounds** - and has grown the one thing UI sounds could not reach: a
**processing graph**. One-shot playback, looping, per-voice volume, pause and stop, a position that can
drive a progress bar, and a list of devices to choose between, and underneath them a Web Audio shaped
graph of nodes - oscillators, filters, delays, a worklet for the application's own DSP - that renders
on its own thread at the context's own rate. The graph is additive: every clip behaviour below is
unchanged except where section 8 records otherwise. Not in this feature, and not planned on the
strength of it: recording and capture, and MIDI. Streaming music with seek **is** in scope, and it is
the only path: every clip streams. Opening reads and validates a header, and the decoder reads the rest
as the sound plays, so a click and a five-minute track take the same call and neither is held whole.

## 1. The rung: 3

`Kolvir.Feature.Audio`, one package, the four-folder layout of `FEATURE-COST-POLICY.md` section 4.

Rung 1 is unavailable for the same reason it was for badging: sound belongs to an application rather
than to a control, `Application` is retained by every application, and there is no call site whose
mere existence keeps the code out of the deliverable.

Rung 2 is wrong for a reason badging only half shares. A device and its thread have to exist before a
sound is played, so the work would have to happen at application startup, and rung 2 puts that work in
`Kolvir.Backend.<platform>` - which every application of that platform ships whether it makes a noise
or not. Worse than the bytes: audio needs native interop on all three platforms, and the backend
assemblies are already large, correctness-critical code that would be assembled for a feature most
applications never turn on.

So the feature takes rung 3 and the package is the opt-in. Nothing in `Kolvir` and nothing in a
`Kolvir.Backend.*` project names it: audio needs no window, so the package reaches the platform
directly and the backends keep their existing seams untouched. That is a stronger separation than
badging achieved, where the Win32 half still needed a message filter.

The surface consequence is section 5's rule again: a separate assembly cannot add members to
`Application`, so everything is an extension block.

## 2. What each platform actually offers

| | Windows | macOS | Linux (GTK4) |
|---|---|---|---|
| Enumerate outputs | `IMMDeviceEnumerator` (id, friendly name, default role) | HAL: `AudioObjectGetPropertyData` on `kAudioHardwarePropertyDevices`, filtered to devices with output streams | `pa_context_get_sink_info_list` |
| Default device | `eConsole`/`eMultimedia` role | `kAudioHardwarePropertyDefaultOutputDevice` | `pa_context_get_sink_info_by_name("@DEFAULT_SINK@")` |
| Play to a chosen endpoint | one `IXAudio2MasteringVoice` per device, with the MMDevice id, through `Vortice.XAudio2` | one `AudioQueue` per device, with `kAudioQueueProperty_CurrentDevice` set to the device UID | one `pa_stream` per device, named after the sink |
| Mixing and resampling | the graph mixes and resamples into one float stream; XAudio2 converts that to the mastering voice | the graph mixes; AudioQueue converts | the graph mixes and resamples; the server mixes across streams |
| Decode | Media Foundation, or ours | AVFoundation/AudioToolbox, or ours | GStreamer, or ours |
| With no sound server | normal on any desktop | normal | **the common case on a bare VM or a container** |

Measured, not assumed - all three spikes ran on `linux`, `mac` and `windows`; the runs are recorded
in section 9.

- **XAudio2 2.9 has no device enumeration.** `IXAudio2::GetDeviceCount`/`GetDeviceDetails` are the
  XAudio2 2.8 API; 2.9 deprecated them, and the header confirms slots 11 and 12 are now
  `GetPerformanceData` and `SetDebugConfiguration`. Enumeration has to come from MMDevice whatever
  plays the sound, and the id that ties the two together is the MMDevice id string that
  `CreateMasteringVoice` accepts.
- **XAudio2's voice interfaces cannot be driven by hand from .NET.** Its vtables are hand-declared:
  about 30 slots for `IXAudio2Voice` plus `IXAudio2SourceVoice`. Attempting it, the master voice's
  `GetVoiceDetails` returned garbage and `IXAudio2SourceVoice::GetState` fast-failed. Binding a device
  works - `XAudio2Create` plus `CreateMasteringVoice` succeed on the default and on an explicit id -
  but a `SourceVoice` is not reachable that way, and a source voice is the whole feature.
- **`Vortice.XAudio2` fixes exactly that, and was measured.** 3.8.3, MIT, on the `Remote Audio`
  endpoint: mastering voice on an explicit MMDevice id, source voice with `BufferEnd`/`StreamEnd`
  callbacks, `Volume` set and read back at 0.50, native `LoopCount` giving three loop-ends for a
  200 ms clip, and pause/resume through `Stop()`/`Start()` with the queued buffer intact - paused at
  23,814 samples, still 23,814 after 150 ms, resumed to 30,429. That covers every v1 behaviour:
  one-shot, loop, volume, pause and stop, and completion.
- **`SamplesPlayed` is zero after a stream ends**, because ending the stream stops the voice. Read it
  mid-stream (7,497 samples at half way through a 400 ms clip) or not at all. This is the clock rule
  in section 3 being right for a reason nobody predicted: the platform's own counter is not a
  position.
- **The wrapper has two sharp edges, both handled in section 6.** Its packages ship `lib/net10.0` and
  not `-windows`, so an unconditional reference compiles on the macOS and Linux legs and fails only
  at runtime - it must be scoped to the Windows target group, which was verified by building a
  `net10.0-macos` project against it. And it resolves `xaudio2_9.dll`, then `xaudio2_8.dll`, then
  `xaudio2_9redist.dll`, and throws from a static constructor if none is found, so the package probes
  for the DLL itself first and reports a null device rather than letting a type initialiser explode.
- **`AVAudioEngine` cannot choose an output.** It always renders to the system default; per-device
  selection on macOS means CoreAudio. `AudioQueue` takes `kAudioQueueProperty_CurrentDevice` as a
  device *UID* (a `CFString`), not a device id, which is a different identifier from the one
  enumeration returns - and the property takes a *pointer to* the `CFStringRef`, not the reference,
  which is a segfault if you get it wrong.
- **`AudioQueue` runs with no run loop.** `AudioQueueNewOutput` with a null run loop and a null run
  loop mode starts and plays on its own threads, which is what a UI-sound engine wants: no
  `CFRunLoop` to own and no thread of ours in the path.
- **`pa_simple` was the wrong API for a pull-shaped stream.** It has no sink list, so enumeration
  needs the asynchronous `pa_context` and its main loop whatever plays the sound - and it cannot
  answer "is there room", which is why it blocks. Playback therefore uses `pa_stream` with
  `pa_mainloop_prepare`/`pa_mainloop_poll`/`pa_mainloop_dispatch` driven from the package's own
  thread and `pa_stream_writable_size` for the question. This is the one place the Linux half is
  fiddly rather than small, and it is the least testable code in the feature.
- **`pa_context_get_server_info` could not be decoded.** `default_sink_name` read as garbage from the
  `pa_server_info` layout, so the default is resolved with `pa_context_get_sink_info_by_name` on the
  literal name `@DEFAULT_SINK@`, which returns an ordinary `pa_sink_info`.
- **Everything here is in-box except two libraries.** Linux's `libpulse` is a system library and the
  one place a missing library has to read as "no audio device" rather than as an exception;
  `Vortice.XAudio2` is the package's only NuGet dependency and gets the same probe-first treatment.
- **One machine with no hardware is a useful test.** The Windows machine used for the spike has no
  PnP sound device and no registry render endpoints, but one active MMDevice render endpoint:
  `Remote Audio`, a virtual endpoint. Enumeration and the default-role lookup agreed on it, and
  XAudio2 and WASAPI both played through it. A virtual endpoint is still an endpoint, so the
  null-device path is not what that machine exercised - it is exercised by having no endpoint at all,
  which on Linux is the normal state and is why section 4 exists.

## 3. The API

```csharp
services.AddAudio();                                       // the opt-in

var audio = services.GetRequiredService<IAudioEngine>();

foreach (var device in audio.Devices)                      // real devices, then the null device
{
    Console.WriteLine($"{device.Name} ({(device.IsDefault ? "default" : "available")})");
}

// Every clip streams: the header is read and validated, the rest is decoded as it plays.
var clip = await audio.OpenAsync(stream);                  // AudioClip: format, duration?, codec, tags
clip.Play();                                               // default device, fire and forget
clip.Play(volume: 0.4f);

// A format with no header has nothing to recognise, so the caller declares it.
var pcm = await audio.OpenAsync(File.OpenRead("voice-memo.raw"), new RawPcmOptions
{
    SampleRate = 16_000, Channels = 1, Encoding = RawPcmEncoding.Int16,
});

using var voice = clip.Start(device: device, loop: true);
voice.Volume = 0.6f;
voice.Loops = false;                                       // live: the pass in progress ends at its end
voice.Pause();
voice.Stop();

var where = voice.Position;                                // where in the clip, right now
```

The graph those calls now render through has an API of its own - `AudioContext`, `IAudioNode`, `AudioParam` and the node inventory - described in [AUDIO-GRAPH.md](AUDIO-GRAPH.md). `clip.Play()` and `Voice` are a facade over it rather than a second implementation, and `audio.GetContext(device)` hands an application the context a device renders into, so its own nodes render in the same graph rather than beside it.

The rules, each one already the rule somewhere else in the library:

- **The position is computed, never accumulated.** A voice records the anchor it started from and the
  timestamp it started at; `Position` is that anchor plus the elapsed clock, minus pauses. The same
  rule as `ImageData`, for the same reason: a progress bar driven by it stays right even when the
  audio thread is late, and a paused voice is frozen at a stored position rather than at wherever a
  counter happened to be.
- **Nothing calls the application on the audio thread.** `Finished` and device changes are posted
  through `Application.BeginInvoke`, which is the rule `Timer` follows. The render thread allocates
  nothing, takes no lock the UI thread holds, and never touches the control tree. That now includes a
  worklet: an `AudioProcessor` runs on the render thread, so its per-quantum work allocates nothing
  and its notifications to the application go through the same channel.
- **The application owns the clip and disposes it; the engine owns the voices.** Assigning a clip to
  two voices is ordinary, and the thing to be careful with is the voice rather than the clip:
  disposing a `Voice` that is still playing is what stops the sound. A clip is `IDisposable` and owns
  its decoder and - unless `AudioLoadOptions.LeaveOpen` says otherwise - its stream, so disposing it
  ends the read; a clip must outlive every voice playing it.
- **A clip's duration is `TimeSpan?`.** It is the container's declaration - an uncompressed file's
  data-chunk size, a compressed file's frame count - and null when the source did not say and cannot
  be asked: a progress bar with no maximum is honest and one with a guessed maximum is not. A caller
  that does not want to think about it writes `clip.Duration ?? TimeSpan.Zero`.
- **A streamed clip reports what the file states about itself, and null when it states nothing
  measurable.** `OpenAsync` reads a tag, a header or a container index and stops there. For MPEG audio
  that means a frame count from a Xing, Info or VBRI tag, or - for a file whose frames are all one
  length - the arithmetic that a constant-bitrate file allows: its length over one frame's length is
  its frame count and its bits over its bitrate is its duration. The file has to prove it first, by
  dividing evenly and by having the same frame at its end and at a few points inside, which a
  variable-bitrate file does not do by accident. See `Mp3ConstantBitRate`. What it never does is scan:
  decoding the file to count the frames is the cost streaming exists to avoid, so a tagless
  variable-bitrate MP3 is null. A UI showing a null must say "unknown" rather than `0.00 s` - the
  second is a claim that the clip is empty.
- **A voice says why it ended.** `Voice.EndReason` is `StreamEnded` for a sound that played out and
  `Stopped` for one the application stopped - and a stop still raises no finished handler, because
  the caller who stopped already knows. `Voice.Seek` moves a voice to a position and keeps playing
  from there; `Voice.CanSeek` is what a UI asks before it enables a scrubber.
- **Looping is live, and it is the voice's.** `Voice.Loops` can be set on a sound that is already
  playing: turning it off lets the pass in progress end at the end of the stream, which is an
  ordinary `StreamEnded` rather than a failure, and turning it on wraps the pass that is playing.
  `Start(loop: true)` and the setter are the same switch, so both refuse a stream that cannot seek
  with `NotSupportedException`; a UI binds its checkbox to `Voice.CanSeek` rather than waiting for
  the throw. A voice that has already ended is not resurrected by setting it - start a new voice.
- **A loop wraps ahead of the end.** The feeder re-seeks to zero while its tail is still in the ring,
  so the junction is one continuous stream of frames: nothing missing, nothing duplicated. The slack
  is half a second, or the ring's own depth when that is smaller (384 ms at 8 kHz) - it is internal
  and not a setting. A loop switched on once the feeder has already reached the end still wraps, out
  of whatever is left in the ring; if that runway is shorter than the seek and refill take, the
  difference is played as silence and `Voice.Underruns` counts it. Measured zero with 40 ms of runway
  left on a WAV, whose seek is byte arithmetic; an MP3 rebuilds a frame, and still fits in 2 ms.
- **A voice belongs to the device it started on.** If that endpoint disappears the voice goes `Lost`
  and stops; it does not migrate to the new default. `Play()` with no device resolves the default at
  the moment of the call.
- **Opening validates the header; playback validates the rest.** `OpenAsync` throws on a stream
  whose header it cannot read, on every machine, whether or not there is anything to play it through:
  a machine with no audio must not be a machine where bad containers go unnoticed. The failure is an
  `AudioFormatException`, which names the provider that claimed the bytes and could not read them -
  or says that no registered provider claimed them at all, which is the different bug report. The old
  buffered `Load` decoded eagerly, so corruption anywhere in a file failed at load time on every
  machine; that guarantee is gone with the buffer. Corruption past the header now surfaces at
  playback as `Voice.EndReason == PlaybackEndReason.Faulted`, with the decoder's message in
  `Voice.Failure`. Formats come from a list the application composed: `AddAudio()` registers the two
  this package ships, and a format package registers its own.
- **`audio.Path` is the diagnostic**, in the same form as `GraphicsPath`: `XAudio2`, `CoreAudio`,
  `PulseAudio`, or the reason it bound to nothing - `audio (libpulse is not installed)`,
  `audio (no platform)`. One line, because when a machine makes no noise the first question is what
  the feature thinks it is talking to. A stream that fails mid-run keeps its reason too, so a device
  that went away is readable rather than reported as a silent machine.

## 4. Devices, and the null device

`Devices` is never empty and `DefaultDevice` is never null. Both invariants are kept by a
`NullAudioDevice` that is always in the list and becomes the default when no real device exists. The
alternative - `null` for the default and an empty list - would put the same `if` in every application
that plays a sound, and the interesting case is not "no audio device" anyway: it is "no sound server
on this Linux machine", which is the normal state of a VM, a container and a CI runner.

The rules that make it a device rather than a stub:

- **It is clock-driven, not instant.** A voice on the null device takes exactly as long as it would on
  speakers: `Position` advances, `Loop` wraps at the duration, and `Finished` arrives when the clip
  would have ended. A device that completed immediately would break the one thing applications do
  with audio - play the next sound when this one finishes - on precisely the machines least likely to
  be watched.
- **It is honest about why.** `AudioDeviceInfo` carries `IsNull` and a `Reason` string - `no sound
  server`, `no output device`, `permission denied` - and `Path` reports it. Silence that cannot be
  explained is the failure mode this pattern risks.
- **It is a real implementation.** It is not a mock for tests: it ships, applications may select it
  deliberately (a silent mode, an offline render), and a test that runs against it is testing the
  same code path an application without sound runs.
- **It really renders and throws the samples away.** The null device is an ordinary sink at the
  device's rate and channel count, so a graph on it is the same graph with the same clock and the
  same latency, and a silent machine costs one render thread per context rather than a timer per
  engine. That is the price of one code path, and it is the change section 8 records.

## 5. What the platforms cannot do

Stated in the feature's own terms, the way the badge feature states its own:

- **Linux with no sound server** - no real device; the null device is the default and `Reason` says
  so. Playback is silent and correct; nothing throws.
- **Linux with no `libpulse`** - the same outcome, with `Reason` naming the missing library. The
  library is loaded with `NativeLibrary.TryLoad`, so a machine without it degrades rather than
  crashes at type initialisation.
- **A device removed mid-playback** - the voice stops and reports `Lost`. It does not follow the new
  default. Windows and PulseAudio both report device changes; macOS reports them through the HAL
  property listeners.
- **Per-device latency reporting** - measured on Windows and PulseAudio, estimated elsewhere, and
  marked as an estimate rather than dressed up as a measurement. Per-voice effects and panning are no
  longer on this list: they are graph nodes, so they exist on every platform by construction.

## 6. Layout

```
../src/features/Kolvir.Feature.Audio/
    common/     the processing graph, IAudioEngine, AudioDeviceInfo, AudioClip, Voice, the format seam,
                and the WAV and raw PCM providers
    windows/    MMDevice enumeration, one XAudio2 mastering voice per device
    macos/      CoreAudio enumeration, one AudioQueue per device
    linux/      libpulse enumeration, one pa_stream per device
```

`common/` holds everything that is not a platform call, including the whole processing graph, the null
sink and the format seam - the providers included, because all three are ordinary code. A compressed
format is a package of its own rather than a file here, because its dependency is the reason it
exists. The platform folders hold
`IPlatformAudio`: enumerate, and open one `IPlatformSink` for one device - an open stream at a rate
and a channel count that takes interleaved float blocks. That is a smaller interface than the one it
replaces, and every behaviour a voice has - looping, volume, pause, position, the end of a clip - is
written once against it, in the graph.

Three format packages exist, each with one managed dependency and one `Add...Audio()` extension:

| Package | Dependency | Claims | Streams | Seeks a stream |
|---|---|---|---|---|
| `Kolvir.Feature.Audio.Mp3` | NLayer | an MPEG frame header or an ID3v2 tag | yes | yes, to a frame |
| `Kolvir.Feature.Audio.Flac` | PureFlac | the `fLaC` marker | yes | yes, by rebuilding the decoder at a frame |
| `Kolvir.Feature.Audio.Ogg` | NVorbis | the `OggS` capture pattern | yes | yes, to a granule position |

The last two columns are facts about the formats rather than about the seam, and they are why
`AudioClip.CanSeek` is asked rather than assumed. A package is registered like
`services.AddAudio().AddOggAudio()`, in either order, and an application that plays only a WAV
restores none of the three.

**A streamed FLAC seeks by being rebuilt, not repositioned.** PureFlac's decoder has no `Seek`, no
`Reset`, and a read-only `SamplesDecoded`, but it can be *constructed* anywhere - so a seek writes a
fresh `fLaC` marker and `STREAMINFO` ahead of the bytes from a frame boundary and hands that to a new
decoder. The boundary comes from the file's `SEEKTABLE` when it has one, which costs no probing at
all, and otherwise from validated frame headers: a sync code, its CRC-8, and the following frame
beginning where this one's block size puts it. Those pairs are monotone in the file's byte offsets, so
the search estimates from the file's proportions, corrects, and bisects only when the estimate misses -
and it keeps the pairs it validated, so a scrubber drag converges in one or two probes per seek.

Four shapes inside the seam are worth naming, because they decide the platform halves:

- **One stream per device.** The graph mixes every node into the destination's stereo (or mono)
  output, so a device has a stream and a voice is two nodes in it. Nothing loops natively any more: a
  loop is a `AudioBufferSourceNode` reading its own buffer again, which costs nothing and behaves the
  same on all three platforms.
- **The sink says what its channels mean.** Interleaved float frames and a count are not a layout: two
  samples per frame are the front-left and front-right pair on a stereo endpoint and something else on
  a 5.1 one. `IPlatformAudio.Channels` reports what a device mixes to, asked where the device was
  enumerated because the sink opens on the render thread, which has no COM apartment to ask from
  itself. On Windows that becomes a mastering voice as wide as the endpoint and a source voice whose
  `WAVEFORMATEXTENSIBLE` mask is `0x3`; on PulseAudio a stream channel map; on Core Audio the stereo
  pair is the convention a two-channel `AudioStreamBasicDescription` already states.
- **Clips are float32 planes.** The providers scale 8-, 16-, 24- and 32-bit integers and pass
  32-bit floats through, and the sinks take interleaved float, so between the decoder and the device
  nothing is converted - and a clip is a `Span<float>` per channel rather than a byte buffer.
- **The graph is pulled, not pushed.** A render thread asks the graph for a fixed quantum of 128
  frames at the context's own rate and hands the driver a block of two quanta; the driver offers the
  block to the sink and, if the device has no room, waits for the platform's own completion signal.
  That is what keeps graph code off platform callback threads and lets an offline context render the
  same graph with no thread at all.

**`Vortice.XAudio2` is the package's one NuGet dependency, and it is Windows-only in two senses.** It
belongs in the `net10.0-windows` item group of the package's project file and nowhere else: its
assembly targets plain `net10.0`, so an unconditional `PackageReference` restores and compiles on the
macOS and Linux legs too and would fail only when a voice was created. The reference is scoped, and a
build of the non-Windows targets is how that scoping is checked.

It is also the one place the package calls a third-party assembly, so it is treated the way `libpulse`
is: probed before use, and never the reason a call throws. `NativeLibrary.TryLoad` on `xaudio2_9.dll`
happens first; if it fails, Windows reports the null device with a reason, exactly as Linux does
without `libpulse`.

The package does not reference SkiaSharp and does not depend on a display: it references `Kolvir` for
`Application`, `TimeProvider` and the service-extensions pattern, `Vortice.XAudio2` on the Windows
target only, and nothing else.

## 7. Testing

- **A pump instead of a clock.** A context built in manual mode renders only when the test asks it
  to, so a test renders a quantum, asserts on the samples, and renders the next - the same renderer,
  the same block and the same sink as the realtime path, with the waiting removed. No test sleeps,
  waits on a wall clock or starts a thread: `TestTimeRuleTests` fails the build if one does. Offline
  rendering is the same idea without a sink at all, and is what the golden-PCM tests compare against.
- **A capturing device for the samples.** Internal to the test project: the same timeline, with the
  frames it would have written retained, so volume scaling and WAV decoding are checked on numbers
  rather than on ears.
- **One test per invariant that the null device exists for**: `Devices` never empty, `DefaultDevice`
  never null, a queued sequence of clips takes the same wall-clock time with no devices as with one,
  and a corrupt stream fails identically either way.
- **No CI job opens a device.** CI has no sound server on any leg, so the platform halves are checked
  by a harness on `mac`, `linux` and `windows` and recorded in section 9, the same way the badge
  feature recorded its platform runs. The demo gains an **Audio** page - a tone, a sweep, a looping
  clip, a device picker and a position readout - which is how a human checks the half no test can.

## 8. Decisions

| Decision | Why, and what was rejected |
|---|---|
| Rung 3 package | Section 1. Rejected: a seam in `Kolvir.Backend.*` (every application pays, and the backends are the wrong place for a feature most apps never enable). |
| UI sounds, and then the graph they needed | One-shot, loop, volume, position, pause/stop, and beneath them a Web Audio shaped node graph that renders on its own thread. Rejected for now: streaming music with seek, capture, MIDI. See [AUDIO-GRAPH.md](AUDIO-GRAPH.md). |
| Devices are enumerable and selectable | Requested, and it is cheaper to do now than to retrofit: it decides the API shape (`Start(device:)`), and on Linux it forces the asynchronous `pa_context` for enumeration rather than the simple API alone. |
| A `NullAudioDevice`, always present and the default when nothing else is | Never-empty `Devices`, never-null `DefaultDevice`, no `if` at every call site, and a silent machine is the common case on Linux VMs and CI. It is clock-driven so timing-dependent application logic keeps working, and it carries a `Reason` so silence is explainable. |
| No third-party audio **engine** | Unchanged for engines and native code. A managed *decoder* is a format package's dependency - Kolvir.Feature.Audio.Mp3 carries NLayer and nothing else does - which is D12 of AUDIO-FORMAT-PLAN.md. Rejected SDL2 (brings a competing window and event loop), miniaudio (a native blob in the deliverable), NAudio (Windows only, and a wrapper over WASAPI anyway). Everything used is in-box except `libpulse`, a system library rather than a shipped one - and `Vortice.XAudio2`, see the next row. |
| Windows playback is XAudio2 through `Vortice.XAudio2` | XAudio2 enumerates nothing in 2.9, so MMDevice was needed regardless, and its voice interfaces cannot be hand-declared from .NET (measured: garbage from `GetVoiceDetails`, fast-fail in `GetState`). The wrapper is MIT, 65 KB itself, and was measured doing every v1 behaviour - device selection, callbacks, volume, native loop, pause/resume. What it buys is that the package stays a thin shim on all three platforms: XAudio2 mixes, resamples and loops, so there is no Windows-only mixer here. Rejected: hand-rolled WASAPI (works, was spiked, but XAudio2 gives no volume, no loop and no mixing, so Windows alone would need a mixer and a render thread), XAudio2 behind our own vtable interop (the measurement above), and WASAPI exclusive mode (section 10 on latency). |
| WAV in managed code first, and a compressed format as a package of its own | WAV is a *provider* in the list, not a reader in front of it, and a compressed format is its own package with one managed dependency rather than a vendored single file. Zero native cost, and WAV covers UI sounds. Vorbis/MP3 arrive as packages with one *managed* dependency each - MIT, no native code - rather than as a vendored copy or as Media Foundation and GStreamer for a beep. `Kolvir.Feature.Audio.Mp3` is the first: the audio feature names no decoder, and an application that plays only WAV restores nothing extra. |
| Clips are normalised to float32 planes on load | One format for the graph to render in, the format all three sinks take, and the only format in which a mix can be summed without clipping at an intermediate step. Rejected: 16-bit PCM, which was right when a platform played the samples and wrong the moment the package recorded them; and keeping each file's own width, which would make a 24-bit file sound wrong wherever nobody converted it. |
| Position computed from a clock | Section 3. Rejected: a frame counter incremented by the audio callback, which is wrong the moment a callback is late and wrong in a different way when the clock is a test's. |
| No hotplug events in v1 | A snapshot list and `Refresh()`. The change notifications exist on all three platforms and are a follow-up, not a v1 requirement. |
| The graph is Web Audio's, in C#'s spelling | The shape is specified to the level of coefficient formulas, so "the same graph renders the same samples" is a claim a test can hold. Types are `PascalCase`, interfaces take `I`, parameters are `camelCase`, and events follow `AddXHandler` rather than `on*`. Rejected: a design of our own, which would buy nothing a reader could look up. |
| Pause is a 5 ms fade, and resume starts a new source | A source stopped at a quantum boundary is a step discontinuity, and a step is a click. Five milliseconds is short enough not to be heard as a fade. Rejected: `context.Suspend()`, which pauses every other voice on the device. |
| A worklet is an ordinary `AudioProcessor` | There is nothing to load and nothing to name, so `AddModule(name, factory)` and a registry would have no members and a string to misspell. A processor shares the heap with the UI thread, so the port and its messages would imitate a realm boundary this library does not have. |

## 9. Steps

Steps 14-17 describe the history that led here. Step 20 supersedes their `Load`/`IsStreamed`/buffer
language: the buffered path, its 64 MiB decoded-size limit and the `IAudioStreamProvider` opt-in are
gone, and every clip streams.

| # | Step | State |
|---|---|---|
| 1 | Spike Linux: `libpulse` enumeration of sinks and playback to a chosen sink on `linux` (pipewire-pulse) | **done** |
| 2 | Spike macOS: CoreAudio enumeration and `AudioQueue` playback to a chosen device on `mac` | **done** |
| 3 | Spike Windows: MMDevice enumeration and playback on an id, including the no-device path | **done** |
| 4 | `common/`: `IAudioEngine`, `AudioDeviceInfo`, `AudioClip`, `Voice`, the timeline, the null device, WAV decoding | **done** |
| 5 | `linux/`: `IPlatformAudio` over libpulse, with `NativeLibrary.TryLoad` and the reason strings, and `AddAudio()` | **done** |
| 6 | `windows/`: MMDevice enumeration, XAudio2 voices through `Vortice.XAudio2`, scoped to the Windows target | **done** |
| 7 | `macos/`: CoreAudio enumeration and AudioQueue output | **done** |
| 8 | Tests: the timeline, the null device's invariants, WAV decoding, volume - now as sink and PCM assertions rather than voice assertions | **done** |
| 9 | Demo **Audio** page; `DEVELOPER-GUIDE.md` section; `FEATURE-COST-POLICY.md` worked example | **done** |
| 10 | `common/Graph`: the renderer, `AudioParam` and its timeline, `AudioBuffer` over native memory, the command ring, the three drivers, `AudioDestinationNode`, `GainNode`, `ConstantSourceNode` | **done** |
| 11 | The port: `AudioBufferSourceNode`, one sink per platform, `Voice` over the graph, and `IPlatformVoice` deleted | **done** |
| 12 | The node inventory: oscillator and waves, delay and filters, the routing pair, panner and compressor, convolver and analyser, and the worklet | **done** |
| 13 | The graph reference (`AUDIO-GRAPH.md`), `DEVELOPER-GUIDE.md`'s graph section and the sample's Graph page | **done** |
| 14 | `common/Formats`: the format provider seam (`IAudioFormatProvider`, `AudioFormatProvider`, `AudioClipFactory`, `AudioFormatException`), WAV ported onto it, raw PCM, and `Load(Stream, options)` | **done** |
| 15 | The clip as a resource: `Format`, nullable `Duration`, `CanSeek`, `IsStreamed`, `Codec`, `Tags`, `IDisposable` with its ownership rules, and `Voice.EndReason` | **done** |
| 16 | `Kolvir.Feature.Audio.Mp3`: NLayer, `Mp3AudioFormatProvider`, `AddMp3Audio()`, `AudioLoadOptions.ScanForDuration`; then ID3v2 and ID3v1 tags, and WAV `LIST/INFO` | **done** |
| 17 | Streaming: `IAudioStreamDecoder`, `IAudioStreamProvider`, `StreamSourceNode` over a bounded ring and a feeder thread, `OpenAsync`, streamed seek, `IsBuffering` and `Underruns` | **done** |
| 18 | The demo's MP3, streamed clip, scrubber, cover art and buffering indicator | **done** |
| 19 | `Kolvir.Feature.Audio.Flac` on PureFlac and `Kolvir.Feature.Audio.Ogg` on NVorbis, each a package and a registration and nothing else | **done** |
| 20 | Streaming only: `Load`, `BufferLimit`, `AudioClipData` and `IAudioStreamProvider` removed; `IAudioFormatProvider.OpenAsync` is the one seam; WAV and raw PCM gained stream decoders; `OpenFromPathAsync` stays the path overload | **done** |

### Spike runs

Three throwaway console programs, kept out of the repository; what they printed is the evidence for
section 2.

**linux** - Ubuntu 24.04, x64, .NET 10.0.15, `pipewire-pulse`, one sink.

```
libpulse: both libraries loaded
context state: 4 (READY)
  sink 50: name 'xrdp-sink' description 'xrdp-sink' format 3 rate 44100 channels 2
  default sink: "xrdp-sink"
sinks: 1, default: 'xrdp-sink'
  played 440 Hz to default (dev: null): write ok, drain ok
  played 440 Hz to first sink 'xrdp-sink': write ok, drain ok
PASS
```

**mac** - macOS arm64, .NET 10.0.12, three output devices.

```
CoreAudio and AudioToolbox: loaded
  device 117: name 'USB Audio Device' uid 'AppleUSBAudioEngine:C-Media Electronics Inc.:...'
  device 111: name 'LG UltraFine Display Audio' uid 'AppleUSBAudioEngine:LG Electronics Inc.:...'
  device 105: name 'Mac mini Speakers' uid 'BuiltInSpeakerDevice'
outputs: 3, default id 117 'USB Audio Device'
  played 440 Hz to default (CurrentDevice not set): queue started, ran and stopped
  played 440 Hz to uid 'AppleUSBAudioEngine:C-Media Electronics Inc.:...': queue started...
  played 440 Hz to uid 'AppleUSBAudioEngine:LG Electronics Inc.:...': queue started...
  played 440 Hz to uid 'BuiltInSpeakerDevice': queue started, ran and stopped
PASS
```

Each device play also read `kAudioQueueProperty_CurrentDevice` back and compared it with the UID it
had just set, so "started" means "started on that device" rather than "started".

**windows** - Windows 11 x64, .NET 10.0.14, `Audiosrv` running, no hardware endpoint.

```
render endpoints (active): 1, (all states): 1
  device {3.0.0.00000002}.{6C26BA7D-F0B2-4225-B422-8168C5261E45}: name 'Remote Audio'
default render endpoint: {3.0.0.00000002}.{6C26BA7D-F0B2-4225-B422-8168C5261E45}
device list and default agree
xaudio2: mastered a voice on the default device
wasapi: rendered 15964 frames in 400 ms (expected about 17640), buffer 970 frames
vortice.xaudio2: played 400 ms, 7497 samples at half way, stream end fired, volume read back 0.50
vortice.xaudio2 loop: 3 loop ends in 600 ms, 23814 samples, paused at 23814 then resumed to 30429
PASS
```

The first three lines are the package's own MMDevice interop; the `wasapi` line is the hand-rolled
alternative, kept because it is what the decision in section 8 was measured against; the `vortice`
lines are the path the package takes. The loop line is the important one: a 200 ms clip with
`LoopCount = 255` reported three loop-ends in 600 ms, and a `Stop()` froze the sample count while
`Start()` resumed it, so loop, pause and resume need no code of ours on Windows.

### The platform halves, run on the real machines

The programs above were throwaway spikes. What ships was then exercised the way an application uses
it - `AddAudio()`, `IAudioEngine`, `OpenAsync`, `Start` - on all three hosts.

**linux** (ubuntu 24.04, pipewire-pulse, one sink):

```
path: PulseAudio
  * xrdp-sink [xrdp-sink]
    No audio device [] (silent: not selected)
default: xrdp-sink
  one-shot at 150 ms: position 151 ms, finished False
  one-shot after 550 ms: position 300 ms, finished True, handler ran 1
  on 'xrdp-sink': position 120 ms
  loop: before 100 ms, paused 101 ms, resumed 221 ms, finished False
```

**windows** (Windows 11, the `Remote Audio` endpoint):

```
path: XAudio2
  * Remote Audio [{3.0.0.00000002}.{6C26BA7D-F0B2-4225-B422-8168C5261E45}]
default: Remote Audio
  one-shot after 550 ms: position 300 ms, finished True, handler ran 1
  on 'Remote Audio': position 150 ms
  loop: before 122 ms, paused 122 ms, resumed 246 ms, finished False
```

**mac** (osx-arm64, three output devices):

```
path: CoreAudio
  * USB Audio Device [AppleUSBAudioEngine:C-Media Electronics Inc.:USB Audio Device:...]
    LG UltraFine Display Audio [AppleUSBAudioEngine:LG Electronics Inc.:LG UltraFine Display Audio:...]
    Mac mini Speakers [BuiltInSpeakerDevice]
default: USB Audio Device
  one-shot after 550 ms: position 300 ms, finished True, handler ran 1
  on 'USB Audio Device': position 300 ms
  on 'LG UltraFine Display Audio': position 220 ms
  on 'Mac mini Speakers': position 174 ms
  loop: before 61 ms, paused 61 ms, resumed 184 ms, finished False
```

Two things the Windows numbers show that the others do not. Its position reaches the end of the clip
before the end is reported, because 300 ms of audio is sitting in the device's buffer while the clock
has already passed it - the position is the clock's and the end is the device's, which is the design
rather than a discrepancy. And it is the only host where a voice's end arrives from two callbacks
(`BufferEnd` and `StreamEnd`); the voice's state guard is what keeps `Finished` to one.

The macOS half was verified from a portable `net10.0` assembly rather than the `net10.0-macos` one,
because that machine's installed .NET-for-macOS pack wants Xcode 27.1 and it has 27.2. The platform
folder is plain P/Invokes with no OS-specific reference, so the code under test is the code that
ships; it builds for `net10.0-macos` on the development machine.

## 10. Risks

- **Linux is where this will look broken.** A VM or a container has no sound server, so the honest
  output is "no output device" - which is why the null device and its reason string exist, and why
  the demo page has to say which device is live rather than pretending.
- **`libpulse` absent changes the failure mode.** It has to be `TryLoad` plus a reason, never a
  `DllNotFoundException` out of a static initialiser.
- **Device selection on macOS was the awkward corner, and it is settled.** `AVAudioEngine` cannot do
  it, so the spike used `AudioQueue` plus `kAudioQueueProperty_CurrentDevice`, on a machine with three
  output devices, and confirmed the selected device by reading the property back. The remaining
  awkwardness is bookkeeping: the UID is a different identifier from the `AudioDeviceID` the HAL
  enumerates with, so `AudioDeviceInfo` has to carry both.
- **Latency is not a goal and will not be one.** Shared-mode output is 10-40 ms; a UI sound wants
  under a hundred. An application that needs tighter than that is out of scope, and saying so early
  is cheaper than being asked to add WASAPI exclusive mode later.
- **The one dependency is a pre-release's shape as well as a package's.** `Vortice.XAudio2` 3.8.3
  pulls `SharpGen.Runtime` **2.4.2-beta** and `Vortice.DirectX` 3.8.3 - five assemblies, about 785 KB
  in the deliverable. That is the price of not writing a Windows mixer and render thread, and it is
  paid only on the Windows target. If a future version of it becomes unusable, the fallback is the
  WASAPI path already spiked, not a rewrite.
- **A silent success can hide a misconfiguration.** An application that expected sound and got none
  has only `Path` and `Reason` to go on, so both have to be exact rather than generic.
