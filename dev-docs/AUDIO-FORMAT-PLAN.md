# The audio format plan

> **Superseded in part (streaming only).** This document describes a design in which `Load` decodes a
> whole file into an `AudioBuffer` under a 64 MiB decoded-size limit and `OpenAsync` is the streaming
> opt-in. That design was built and then removed: `Load`, `BufferLimit`, `AudioClipData`,
> `IAudioFormatProvider.Create` and `IAudioStreamProvider` are gone, and `OpenAsync` is the only way
> to make a clip. Every decision below that assumes a buffered path - D4's `Load` entry points, D7 in
> full, the `DefaultBufferLimit` API sketch, and the CBR-duration reasoning that existed to give
> `Load` an exact length - is historical. Where the two disagree, [AUDIO.md](AUDIO.md) and the code
> are current.

Status: **plan only. Nothing described here is built.** This document proposes a format-provider
seam in `Kolvir.Feature.Audio`, a player-complete `AudioClip`, and a package for the first
compressed format (MP3), so that the API an application uses to load a WAV stream is the same one it
uses to load an MP3 and the same one it uses to stream a file it does not want to hold in memory.

It builds on [AUDIO-GRAPH-PLAN.md](AUDIO-GRAPH-PLAN.md), which is landed: the graph exists, clip
playback is a facade over it, and the graph's own document is [AUDIO-GRAPH.md](AUDIO-GRAPH.md). This
plan adds one document and changes no code; every sentence of `AUDIO.md` and `AUDIO-GRAPH.md` that it
contradicts is listed in D15 in the form it would be rewritten to, so the edit lands with the code
that earns it.

Paths below are relative to `src/features/Kolvir.Feature.Audio/` unless they say otherwise. The rung
does not change: the feature is rung 3 ([FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) section 4),
and the one new package here - the MP3 format assembly - is the same rung, the same four-folder
layout, and the same explicit-registration rule as `Kolvir.Feature.WoffFonts`.

The seam is copied from `IImageFormatProvider` and `ImageDataFactory` in `src/core/Kolvir/Imaging/`,
and from `AddSvgImages()`. That trio is the specification for every rule below; where a rule could not
be copied it says so and says why.

## What the feature is for

The package plays a decoded clip, and the only format it can decode is WAV. That was the right first
decision - a WAV is trivial to produce and decodes in managed code with no dependency - and it stops
being enough the moment an application has music rather than a click. Three things follow, and they
are one feature rather than three:

- **A file format arrives as a package, not as a branch.** An application that plays UI sounds must
  not ship, restore or load an MP3 decoder it will never call.
- **A compressed file is not a buffer.** The package's model of a clip is "fully decoded, in memory,
  plays as many times as you like", and a five-minute stereo MP3 decoded that way is about 100 MB of
  float planes. A player needs the other model too, and it needs it without a second API.
- **A player is not the graph.** The graph can render; it cannot tell you why playback stopped, let
  you seek, or show you a title. Those are clip-and-voice questions, and they are what separates "the
  package can make a sound" from "a Kolvir developer could write a music player".
- **A format is not always something you can detect.** A WAV announces itself in twelve bytes; a raw
  capture announces nothing, and a stream whose container is ambiguous announces the wrong thing. So a
  caller can *declare* what the bytes are, and a declaration has to be a first-class answer rather
  than a fallback bolted onto the side.

The bar this plan is held to is the user's own sentence: *enough information that a Kolvir developer
would be able to make a fully-featured MP3 player application from the interface we expose.* The
checklist in **What a player needs** is that sentence made falsifiable.

## Where the feature stands today

Verified by reading the code, because several decisions below turn on what is actually there.

- **`AudioClip` is one decoded buffer and an engine.** It holds `AudioEngine _engine` (for
  `Play`/`Start`), an `AudioBuffer Buffer` (float planes in native memory), `SampleRate`, `Channels`
  and a non-null `Duration` computed from the buffer. It is not `IDisposable`, and that is a written
  decision rather than an omission: the clip owns nothing, the memory is the `AudioBuffer`'s, and
  `AudioBuffer` has no finaliser - so a clip's samples live as long as the process, which its remarks
  call the right lifetime for a click or a jingle. A long-running application that loads a sound per
  level keeps every one of them, and that sentence is what this plan changes rather than fixes.
- **`WavAudioClipReader` is a static class** that the engine calls directly from `Load(Stream)`. It
  copies the whole stream into a `MemoryStream` and a `byte[]` before it reads anything, accepts
  8/16/24/32-bit integer and 32-bit float RIFF WAVE, and throws `InvalidDataException` or
  `NotSupportedException`. There is no seam to speak of: the format is a `switch` inside the reader.
  The copy is the part D7 removes rather than extends.
- **`AudioBuffer` is public and its constructor is `internal`.** `AudioContext.CreateBuffer` is the
  only way an application can make one. A decoder in a different assembly therefore cannot allocate
  the one buffer type the graph reads, which is the first thing the seam has to fix.
- **`Voice` is two nodes** - an `AudioBufferSourceNode` and a `GainNode` - and `AudioEngine.Start`
  builds them. `Voice.Pause` is a 5 ms fade plus a scheduled stop; `Resume` is a new source at the
  remembered offset; `Position` is a clock estimate. `AddFinishedHandler` says *that* playback ended,
  with no reason attached, and `Stop()` deliberately raises no handler at all.
- **The graph is complete enough to carry this.** `AudioContext` has a command ring and a render
  thread; `AudioBufferSourceNode` already has `Start(when, offset, duration)`, `Stop(when)`,
  `PlaybackRate` and `Loop`; `OfflineAudioContext` renders the same graph with no thread; and
  `AUDIO-GRAPH-PLAN.md`'s last section already reserved the seam this plan fills: *"Reserve a
  streaming-source seam ... a lock-free ring of float blocks the demuxer fills, an underrun counter
  rather than a stall, and an atomic reposition for a seek."* Building `StreamSourceNode` retires
  that item.
- **The demo has an Audio page** (`src/demo/Kolvir.Demo.App/Pages/AudioPage.cs`), which is where a
  human hears what no test can: the platform halves, and now the decoder.

Six corrections to the brief that preceded this document, recorded because a plan built on a mistake
is worse than one that says so.

- **A provider cannot return an `AudioClip`, because a clip holds its engine.** `ImageData` has a
  public construction seam (`ImageData(IImageDataSource)`, `ImageData.FromPicture`) precisely because
  an out-of-assembly provider must build one. `AudioClip`'s constructor is internal *and* takes the
  `AudioEngine`, and `Play()` with no device has nowhere else to get one. D2 resolves this by having
  the provider return the clip's data and the factory build the clip.
- **A VBR MP3's duration is knowable, and NLayer already knows it.** `MpegStreamReader.SampleCount`
  returns the Xing/VBRI count when there is one, and otherwise, **on a seekable stream**, walks the
  frame headers to the end (`ReadToEnd`) and returns the total. So "cannot know without a full scan"
  is true and the scan exists; the decision is whether to pay for it, not whether it is possible.
  NLayer's own `Duration` returns `TimeSpan.Zero` when the count is `-1`, which is exactly the guess
  a nullable `Duration` exists to avoid.
- **The clip owns nothing, and that is now a written decision.** `AUDIO.md` §3 and the type's own
  remarks say a clip owns nothing, that the memory belongs to its `AudioBuffer`, and that a later
  version makes a clip disposable for the streaming case - which is this plan. So `IDisposable` here
  changes a documented stance rather than repairing a bug, and the reasons the stance had (nothing to
  release, no call to forget) no longer hold once a clip owns a stream.
- **Streaming needs a creation seam the brief does not name.** `IAudioStreamDecoder` is the decoder
  contract; something has to *make* one. D10 adds `IAudioStreamProvider`, so the claim search stays one
  search and a provider opts into streaming by implementing a second interface.
- **`OpenAsync` cannot re-read the bytes it sniffed.** The image factory buffers an unseekable stream
  and can rewind it. A streaming open must not buffer, so the 512 bytes read for `CanDecode` are handed
  to the winning provider as a prefix (D5).
- **`Stopped` as a finished reason collides with a documented rule.** `AUDIO.md` says `Stop()` raises
  no handler, and `AUDIO-GRAPH-PLAN.md` D2 records it as "one notification, on the UI thread, never
  for a stop". D11 keeps that rule and makes `Stopped` a readable state rather than a notification.

## What a player needs

The acceptance shape, as a checklist rather than a promise. "Today" is what the package does now;
"This plan" is what stages 0 to 4 leave behind. An application-level feature - a playlist, next-track,
shuffle - is out of scope by design and listed as such.

| A player feature | Today | This plan |
|---|---|---|
| Load a whole file from a stream, path or bytes | WAV only, `Load(Stream)` | any registered format; `Load`, `LoadFromPath`, `LoadFromBytes` |
| Load a format with no header at all | no | declare it: `Load(stream, new RawPcmOptions { ... })` |
| Play a format the package does not know | throws, no provider named | throws `AudioFormatException` naming the provider or its absence |
| Load a large file without holding it all | no | `OpenAsync` streams it; `IsStreamed` says which happened |
| Play a source with no end (a live stream) | no | `OpenAsync` streams it; `Duration` is null and `CanSeek` is false, and both are facts about the source |
| Play, pause, stop | yes | unchanged |
| Volume, fades | step; graph ramps | unchanged |
| Seek, including while paused | **no** | `Voice.Seek`, clamped, no-op when the clip cannot seek |
| Elapsed position | yes, a clock estimate | unchanged for decoded clips; consumed frames for streamed ones (D9) |
| Duration for a progress bar | non-null for WAV | `TimeSpan?`: exact for a decoded clip, from the header when the stream declares it, `null` when it is genuinely unknown |
| Know *why* playback ended | no | `Voice.EndReason`: `Completed`, `StreamEnded`, `Faulted`, or `Stopped` |
| Auto-advance to the next track | only by counting handlers | `EndReason` distinguishes "finished" from "the device went away" from "the decoder failed" |
| Show a buffering indicator | no | `Voice.IsBuffering` and `Voice.Underruns`, read from the UI thread, no event |
| Title, artist, album, track, year, genre, comment | no | `AudioTags`, never null |
| Cover art | no | `AudioTags.Artwork` carries the encoded bytes and its MIME type; `IImageDataFactory` decodes them |
| Repeat one | `loop` on a decoded clip | unchanged for decoded clips; refused for streamed ones (open question 3) |
| Playback rate / pitch | `AudioBufferSourceNode.PlaybackRate` on the graph, not on `Voice` | out of scope for v1 (open question 3) |
| Gapless between tracks | no | open question 2, leaning out |
| Choose an output device | yes | unchanged |
| Survive a device disappearing | `IsLost` | unchanged, and `EndReason` is not used for it: a lost voice is not a finished one |
| Survive a corrupt file mid-stream | n/a (a bad file fails at `Load`) | `Faulted`, with the provider's message |
| Release the memory / the file handle | **no** - the clip owns nothing and is not disposable | `AudioClip` is `IDisposable`; `OpenAsync` owns the stream unless told not to |
| Start the same streamed clip twice | n/a | refused: one decoder has one position (D8) |

## The shape of the API

```csharp
var factory = new AudioClipFactory(audio, [Mp3AudioFormatProvider.Shared]);

// A WAV and an MP3 through one call, and an extension is not what decides.
using AudioClip click = audio.Load(File.OpenRead("click.wav"));
using AudioClip alarm = factory.LoadFromPath("alarm.mp3");

// The same call for a file too big to hold: stream it, and let the header answer first.
using AudioClip track = await factory.OpenFromPathAsync("side-a.mp3");
Console.WriteLine(track.Tags.Title ?? "untitled");
Console.WriteLine(track.Duration?.ToString(@"mm\:ss") ?? "unknown");

if (track.CanSeek)
{
    using var voice = track.Start();
    voice.Seek(TimeSpan.FromMinutes(1.5));
}

// A headerless format has no bytes to recognise it by, so the caller declares it.
using AudioClip pcm = audio.Load(File.OpenRead("voice-memo.raw"), new RawPcmOptions
{
    SampleRate = 16_000, Channels = 1, Encoding = RawPcmEncoding.Int16,
});
```

The seam: `IImageFormatProvider` with audio's nouns, and the options folded into the claim.

```csharp
public interface IAudioFormatProvider
{
    string Name { get; }
    int Priority { get; }
    bool CanDecode(ReadOnlySpan<byte> header, IAudioFormatOptions? options);
    AudioClipData Create(Stream stream, string? extensionHint, IAudioFormatOptions? options);
}

// What every provider in this library derives, so the composition cannot be got wrong.
public abstract class AudioFormatProvider : IAudioFormatProvider
{
    public abstract string Name { get; }
    public virtual int Priority => 0;

    // Not virtual: a provider cannot reach around the rule below.
    public bool CanDecode(ReadOnlySpan<byte> header, IAudioFormatOptions? options) =>
        options is null ? CanDecodeHeader(header) : AcceptsOptions(options);

    // Abstract, not virtual: every provider must say what it takes.
    protected abstract bool CanDecodeHeader(ReadOnlySpan<byte> header);
    protected abstract bool AcceptsOptions(IAudioFormatOptions options);

    public abstract AudioClipData Create(Stream stream, string? extensionHint, IAudioFormatOptions? options);
}

public interface IAudioStreamProvider
{
    ValueTask<IAudioStreamDecoder> OpenAsync(
        Stream stream, string? extensionHint, IAudioFormatOptions? options, CancellationToken ct);
}

public interface IAudioStreamDecoder : IDisposable
{
    AudioFormat Format { get; }
    TimeSpan? Duration { get; }     // the header's claim, or null
    AudioTags Tags { get; }
    string Codec { get; }
    bool CanSeek { get; }
    int Read(Span<float> destination);                 // interleaved frames written
    void Seek(TimeSpan position);
}
```

(`IAudioFormatOptions` and the concrete options types are in D7, next to the load surface they belong
to.)

What a provider hands back, and what the factory turns into a clip:

```csharp
public sealed class AudioClipData
{
    public AudioClipData(AudioBuffer buffer, AudioTags? tags = null, string? codec = null);
    public AudioBuffer Buffer { get; }     // owns it; the factory takes it over
    public AudioFormat Format { get; }     // the buffer's rate and channel count
    public TimeSpan Duration { get; }      // exact: frames over rate
    public AudioTags Tags { get; }         // never null
    public string Codec { get; }           // never null
}
```

The clip, which is the resource:

```csharp
public sealed class AudioClip : IDisposable
{
    public AudioFormat Format { get; }
    public int SampleRate { get; }         // Format.SampleRate, kept
    public int Channels { get; }           // Format.Channels, kept
    public TimeSpan? Duration { get; }
    public bool CanSeek { get; }
    public bool IsStreamed { get; }
    public string Codec { get; }
    public AudioTags Tags { get; }

    public void Play(AudioDeviceInfo? device = null, float volume = 1f);
    public Voice Start(AudioDeviceInfo? device = null, bool loop = false, float volume = 1f);
    public void Dispose();
}
```

And what the voice gains, keeping every member it already has:

```csharp
public sealed class Voice : IDisposable
{
    public bool CanSeek { get; }
    public void Seek(TimeSpan position);
    public bool IsBuffering { get; }
    public long Underruns { get; }
    public PlaybackEndReason? EndReason { get; }   // null until it ends; read it in the handler
    public string? Failure { get; }                // the decoder's message when EndReason is Faulted
}

public enum PlaybackEndReason { Completed, StreamEnded, Faulted, Stopped }
```

## Decisions

Decisions are settled unless they say otherwise. A decision marked *open* is not claimed here, and
the `## Open` section at the end collects them.

### D1. A provider seam, copied from `IImageFormatProvider` down to the remarks

`IAudioFormatProvider` is the image interface with audio's nouns, and every rule it carries is
carried because the image version fought for it:

- **`Name`** is what a failure reports. A load that fails says which parser failed, because "this
  file could not be read" and "the MP3 decoder refused this file" are different bug reports.
- **`Priority`** arbitrates only between two providers that both claim the bytes. Higher wins; at
  equal priority the later registration wins, so an application replaces a provider by registering
  another at the same priority. The built-in WAV and raw PCM providers are priority 0.
- **`CanDecode(ReadOnlySpan<byte> header, IAudioFormatOptions? options)`** gets at most **512 bytes**
  from the start, and is asked in one of two modes. With no options it is the byte test: 512 is
  enough for `RIFF....WAVE` and for `ID3` plus two frames of header; a provider whose format needs
  more should recognise the container here and finish deciding inside `Create`. It is also short
  enough that an open on a network stream costs one read. With options it is a *declaration*: the
  caller has said what the bytes are, and the provider claims on that.
- **`Create(Stream, string?, IAudioFormatOptions?)`** decodes what it claimed. The stream is
  positioned at the beginning and is **seekable exactly when the source was** (D5), and it is
  **not retained**: the data must own fully decoded samples by the time it returns. It receives the
  *same options instance* `CanDecode` accepted, so a provider casts rather than re-tests the type, and
  a declared-only provider may assert that instance is not null.
- **`extensionHint`** is the file extension, without the dot and lower-case, or null. It is a hint
  and nothing else: a stream has no name, and the whole reason this decision exists is the file the
  extension cannot describe - an MP3 that begins with a 96 KB ID3v2 tag begins with `ID3`, not with
  a frame sync, and no extension could have told you that either. **It is not on the public API**
  (D7): it exists on the provider methods because a path knows one, and leaving it out of `Load` and
  `OpenAsync` is what stops a caller believing it decides.
- **Options belong to whoever claimed the bytes.** A provider that recognises a format and then
  receives options of another format must fail rather than ignore them, because an ignored setting
  is indistinguishable from a broken one.

**The composition is `?:`, and never `&&`, and that is the load-bearing detail.** A headerless format
- raw PCM, below - answers `false` to the byte test by necessity: if it answered `true` it would claim
every file nothing else recognised, so an unregistered FLAC would decode as noise instead of
reporting that nobody recognised the bytes. A provider's byte test and a provider's option test answer
*different questions*, and the format that needs the second is precisely the one that must fail the
first. Requiring both (`CanDecodeHeader(header) && AcceptsOptions(options)`) would make the only case
options exist for unreachable, and every headerless format would be permanently unloadable.

**A base class implements it, so no provider can forget it.** `AudioFormatProvider` is
`IAudioFormatProvider` with the two shapes folded into one member:

- `AcceptsOptions` is **abstract**, so a provider that never thought about options does not compile
  rather than silently never being selected.
- The composed `CanDecode` is **not virtual** - which is how C# spells "cannot be overridden"; `sealed`
  applies to an override, not to a base member - so the two shapes cannot drift apart across
  providers.
- A provider is free to implement `IAudioFormatProvider` directly, and the factory takes the
  interface. The base is the route the two formats here take, and the one a package author takes by
  habit, because implementing the rule by hand means re-deriving it.

**The two providers that ship in this package are the pair that proves the rule:**

| Provider | `CanDecodeHeader` | `AcceptsOptions` |
|---|---|---|
| WAV | `RIFF....WAVE` | `options is WavOptions` |
| Raw PCM | `false` | `options is RawPcmOptions` |

Raw PCM is **declared-only**: a bare `.raw` file is just numbers in a stream, and there is nothing in
the bytes to recognise, so it is loadable only when the caller says the sample rate, channel count and
sample encoding. That is the format a voice memo, a game's sound bank or a telephony capture arrives
as, and the reason the options parameter exists at all.

The rules the *factory* enforces are D5 and D6, and they are the ones worth reading twice.

**Rejected:** making the provider a delegate or a `(magic, Func)` pair. A provider has four facts -
name, priority, the cheap test and the decode - and a package author wants a type to implement, a
`Shared` singleton to register and XML documentation to read, which is what the image side already
provides.

### D2. The provider returns the clip's data; the factory builds the clip

This is the one place the image pattern cannot be copied literally, and it is worth being precise
about why.

`ImageData` has a public construction seam because a provider in `Kolvir.Feature.Svg` has to build
one. `AudioClip` has an internal constructor *that takes an `AudioEngine`*, because `Play()` with no
device resolves the default through it. A provider therefore cannot make a playable clip, and the
alternatives are each worse:

- a public `AudioClip` constructor with no engine, whose `Play` throws "this clip was not loaded by an
  engine" - a public member that exists only to fail;
- threading the engine through `Create`, which puts devices into a decoder's signature;
- a process-wide current engine, which D4 forbids for the same reason it forbids a provider registry.

So the provider returns **`AudioClipData`** - the buffer, the format, the tags, the codec name and the
exact duration - and `AudioClipFactory`, in the same assembly as `AudioClip`, composes the clip and
attaches the engine. The interface keeps the shape the brief gave it (`Create`, the stream, the hint,
the options); only the return type moves, from the thing that knows about devices to the thing that
does not.

**`AudioBuffer`'s constructor becomes public** for the same reason. A decoder in
`Kolvir.Feature.Audio.Mp3` has to allocate the buffer type the graph reads, and a public constructor
next to `GetChannelData` is a smaller addition than a factory method that would exist only for
packages to call. Nothing about the safety story changes: the memory is `NativeMemory`, allocated
once, and it is still the caller's job not to free a buffer a node is reading.

**A provider does not always know the length before it decodes.** A WAV says its frame count in
`fmt `/`data`; an MP3 tells you only as the frames arrive. So the buffer is not always allocatable up
front, and the seam has to allow both: a provider that knows the length allocates one `AudioBuffer`
and writes into it, and a provider that does not accumulates decoded chunks and copies them once into
the buffer it finally allocates. The copy is paid only by the unknown-length case, it is bounded by the
same 64 MiB that `Load` refuses above, and it keeps `AudioBuffer` fixed-length - which is what the
graph's nodes need (D2's rejected alternative was the other way round).

**Rejected:** a public `AudioClip` constructor plus an "attached" engine, as above, and a
`ReadOnlySpan<float>` return per channel, which would copy a decoded file twice to avoid one type.

### D3. WAV and raw PCM are providers in the same list, and `AddAudio()` registers them

The user's sentence is the requirement: *"the API an application would use to load a WAV file/stream
should be the same as they use to load an MP3."* So WAV is not a fallback, not a branch in front of
the list, and not a special case at the end of it. `WavAudioClipReader` becomes
`WavAudioFormatProvider`, registered by the same `AddAudio()` that registers everything else, and it
goes through the identical claim-and-create path. A caller cannot tell WAV from MP3 except by
`Codec`.

**Where the registration lives** is a detail that matters: every platform half has its own public
`AddAudio()` and they all call the shared `AddAudioEngine()` in `common/`. The WAV provider **and the
raw PCM provider** are registered there - two lines, one place - so a platform half cannot be added or
edited in a way that forgets them. A format *package* has its own `Add...` (`AddMp3Audio()`) because it
is a separate assembly and has to.

**Raw PCM is a provider for the same reason WAV is.** It needs no dependency, it is the format a
headerless capture or a game's sound bank arrives as, and it is the case that proves D1's composition:
it can only ever be *declared*, because there is nothing in the bytes to recognise. Registering it
beside WAV means the one code path has two members from the first commit rather than one, which is
what makes the seam's shape testable before a compressed format exists.

**Why this differs from the image side, deliberately.** On the image side the built-in raster decoder
is fallback behaviour *outside* the provider list: PNG and JPEG are not providers, a registered
provider outranks the built-in decoder for anything they both recognise, and "nobody claimed it" is
a different failure from "a provider refused it". That design is right for images because the built-in
decoder covers six formats that are always present and one of them (GIF) can be *taken away* by a
provider. It is wrong here for a reason that is about the product rather than the code: WAV is one of
only two formats the package itself ships, and the only one of them that can be recognised from its
bytes at all, so there is nothing for it to outrank and no second path that would ever be reached. A
fallback path would mean two ways to load a file - which is precisely what the user's sentence
forbids. One code path, and a file nobody claims is an error that names the fact.

**WAV lives in the core package because it needs no dependency.** A format package exists to hold a
decoder's dependency - that is the whole reason `Kolvir.Feature.Audio.Mp3` is a package and this one
is not. A RIFF reader is a couple of hundred lines over `BinaryPrimitives` with nothing to add to a
delivery, so it belongs where it is, and a caller can only tell by reading `Codec`.

The cost, accepted: an application that builds `new AudioClipFactory(audio, [])` can no longer read
WAV or raw PCM until it adds `WavAudioFormatProvider.Shared` and `RawPcmFormatProvider.Shared`. That
is the honest reading of "the list is what this factory knows", and the container's `AddAudio()` list
already has both.

**Rejected:** keeping `Load` on the fallback path for WAV. It is the one thing that would make the
API not uniform, and it would leave the old `switch` in `Load` as a second entry point that no test
of the provider seam covers.

### D4. The factory is composed from providers, never ambient

`AudioClipFactory` is `ImageDataFactory`, with the streaming open added:

```csharp
public sealed class AudioClipFactory
{
    public const int HeaderLength = 512;

    // Superseded: DefaultBufferLimit, BufferLimit, Load, LoadFromPath and LoadFromBytes are gone.
    // The surface that remains is the constructor, Providers, OpenAsync and OpenFromPathAsync.

    public AudioClipFactory(IAudioEngine engine, IEnumerable<IAudioFormatProvider> providers);
    public IReadOnlyList<IAudioFormatProvider> Providers { get; }

    public ValueTask<AudioClip> OpenAsync(
        Stream stream, IAudioFormatOptions? options = null, CancellationToken ct = default);
    public ValueTask<AudioClip> OpenFromPathAsync(
        string path, IAudioFormatOptions? options = null, CancellationToken ct = default);
}
```

**There is no `extensionHint` on any of those, and there is no synchronous `Open`.** The hint is a
provider's argument fed by the path (D5); putting it on `Load` would invite a caller to believe it
decides, which is the one belief the whole seam exists to break. And opening a stream reads it - `Format`
must be known before a sample is read - so the operation is genuinely asynchronous and is spelled with
the suffix that says so, the same rule the graph's `ResumeAsync` follows (`AUDIO-GRAPH-PLAN.md` D7).

The provider list is copied and sorted once, in the constructor, and is the factory's for its
lifetime. There is no registry to add to, nothing to unregister, and no lock around a list that cannot
change. Two factories in one process see two different sets; two tests in one process never see each
other's providers. That property is the whole reason not to build a static one, and it is the
property the image feature measured by existing.

**The list is composed by the container, so declaration order is irrelevant.** `AddAudioEngine()`
resolves `IEnumerable<IAudioFormatProvider>` when it constructs the engine, so `AddMp3Audio()` before
`AddAudio()` and `AddAudio()` before `AddMp3Audio()` produce the same list. A registry whose order
mattered would make one of those two spellings a bug.

**The engine owns one factory and delegates.** `IAudioEngine` keeps `Load(Stream)` exactly as it is
and gains the four remaining members above, each forwarding to the engine's factory: `Load(Stream,
IAudioFormatOptions?)`, `LoadFromPath`, `LoadFromBytes` and `OpenAsync`/`OpenFromPathAsync`. An
application that wants its own list - a test with one format, an application with a provider nobody
else registered - constructs a factory over an engine and calls it directly, which is the analogue of
`new ImageDataFactory([SvgImageFormatProvider.Shared])`.

**Rejected:** a static `AudioFormatRegistry` that packages register into, with an `Initialize` or a
module initializer. It is the pattern the image feature removed, for three reasons that all reproduce
here: two tests in one process share it; registration runs whether or not an application wants it,
which is a rung-3 violation; and trimming can no longer prove which providers are reachable.

### D5. Sniff the bytes; claim on a look, never on a name

The order is the image factory's, unchanged: read the header, ask each provider in priority order,
take the first that claims, hand *that* provider the stream. Five specifics for audio:

- **The stream is positioned at the beginning, and is seekable exactly when the source was.** That is
  the contract, and it replaces the image side's "guaranteed seekable", which describes behaviour this
  design does not have and must not build:

  | Source | What the provider is handed |
  |---|---|
  | seekable | `Position = 0`, the stream itself, unchanged |
  | not seekable | a read-only **prefix stream** that replays the bytes already consumed for the claim and then passes reads straight through; `CanSeek` is false |

  So a non-seekable source is **never copied into a `MemoryStream`**, and that is a deliberate
  divergence from the image precedent rather than an omission. `ImageDataFactory.LoadFromStream` does
  exactly that copy (`CopyBounded`, bounded by `BufferLimit`), and it is right for images because an
  image is finite and small - buffering one costs a few megabytes and buys the seek a decoder wants.
  It is wrong for audio because the non-seekable case is a **live MP3 of effectively infinite
  length**: copying it is three times the memory (compressed bytes, decoded samples, and the copy),
  it delays the first sample until the stream ends, and the stream may never end. The bound is what
  makes that concrete for images and what makes it fatal here.
- **Every provider must therefore be a sequential reader**, and the two here are: RIFF chunks and
  MPEG frames are both forward-only. A format that must seek backwards needs one of two things this
  plan does not build: the copy path above, or a declaration that seekability is required so the
  factory can refuse early instead of failing halfway. Deferred, and named in `What this must not
  preclude`.
- **A declared load still reads the 512 bytes before asking.** The factory cannot know whether the
  winning provider will use the header, so it always reads, even when options are supplied - at
  48 kHz stereo 16-bit that is about 11 ms - and the bytes are replayed, so nothing is lost. The read
  loops until 512 bytes or end of stream, so **providers must tolerate a short header**, and a stream
  shorter than 512 bytes still loads if a provider claims what there is.
- **The extension never decides.** `LoadFromPath`/`OpenFromPathAsync` pass the file's extension to the
  provider, normalised (trimmed, lower-case), and a bare stream passes null. Nothing in the claim
  search looks at it: a provider that needs it has misunderstood the interface. That is a rule with a
  test: a WAV named `track.mp3` decodes as WAV.
- **The claim is a look, not a parse.** `CanDecode` must answer from the header - or from the options,
  when the caller declared a format (D1) - and the provider finishes deciding in `Create`. WAV checks
  twelve bytes; MP3 checks `ID3` plus a plausible version byte, or an MPEG frame sync with a legal
  layer and bitrate index. A provider that needs to decode to decide has misunderstood the interface,
  and a file that is claimed and then fails is D6's case, not a reason to widen the header.

**A declared format claims, and a mismatch is reported as a decode failure.** When the caller supplies
options - unless they are exactly `AudioLoadOptions`, which declares nothing (D7) - the options test
decides, so a WAV handed `RawPcmOptions` is claimed by raw PCM and read as numbers, and a FLAC handed
`WavOptions` is claimed by WAV and fails in `Create`. That is coherent: a declaration means "the caller
has already told me what this is", so the failure is a real decode error rather than an unrecognised
file. The one thing that must not suffer is the message, so `AudioFormatException` carries the
declared type's name when options were supplied as well as the provider's, and a reader can tell
"declared WAV, could not decode" from "recognised these bytes and failed".

### D6. Claiming is a commitment; declining is free; `CanDecode` cannot fail a load

The three rules, in the order they bite:

1. **A failure in `Create` ends the load.** It becomes an `AudioFormatException` naming the provider,
   and the search does *not* continue. Handing a file one parser refused to a different parser is how
   a refused file gets read anyway - and for audio the failure mode is worse than for images, because
   a half-decoded MP3 handed to the next candidate can produce a few seconds of loud noise rather
   than a visibly wrong picture.
2. **A provider that throws in `CanDecode` has answered "not mine".** The exception is swallowed
   (except `OutOfMemoryException`) and the next provider is asked. Identifying a stream must not be
   able to fail a load, so a bug in one provider costs that provider the format, not the application.
3. **Declining is free and has no consequence.** A provider is asked about bytes it does not know
   any number of times and pays for none of them.

**When options were supplied and nobody claims, the failure is about the options.** The loop reaching
its end with a non-null `IAudioFormatOptions` means the caller declared a format no registered provider
implements - `new FlacOptions()` in an application without the FLAC package, most likely - and the
failure must say so rather than "nobody recognised the bytes", which is the wrong diagnosis for a
caller who just told us what the bytes were. It is `ImageFormatException`'s
`OptionsNotUnderstood(options.GetType())` (thrown from `ImageDataFactory` at the end of its search),
and `Load` and `OpenAsync` both use it. With no options, the failure stays "no registered provider
recognised the stream".

`AudioFormatException` is `ImageFormatException`'s shape: the provider's name (or empty when nobody
claimed), the inner exception, a message that says which of the two happened, and static
`Unrecognised()`, `OptionsNotUnderstood(Type)` and `TooLargeToBuffer(long)`. It replaces today's
`InvalidDataException`/`NotSupportedException` from the WAV reader, which D15 records. It gains one
thing the image version has no need of: when options were supplied and a provider failed to decode
**declared** bytes, the message names the declared type as well as the provider (D5).

### D7. `Load` decodes and buffers; `OpenAsync` streams; only one of them holds what it reads

> **Superseded.** `Load`, `LoadFromPath`, `LoadFromBytes`, `BufferLimit`, `TooLargeToBuffer`,
> `AudioClipData`, `IsStreamed` and `IAudioStreamProvider` no longer exist. `OpenAsync` and
> `OpenFromPathAsync` are the only entry points, every provider streams, and there is no decoded-size
> bound or buffered fallback. The paragraph below is kept as the record of what was built before.

Two kinds of entry point, and the rule that decides which is which is stated once:

| | `Load` / `LoadFromPath` | `OpenAsync` / `OpenFromPathAsync` |
|---|---|---|
| Result | `IsStreamed == false` | `IsStreamed` is whatever the provider could do |
| Samples | decoded, in an `AudioBuffer` | decoded on demand, by a feeder thread |
| `Duration` | exact | from the header, or a constant-bitrate file's length, or null |
| Input seekable | not required: a non-seekable stream is handed over as a prefix | not required: a non-seekable stream is first-class |
| Input retained | never | the decoder holds it for the clip's lifetime |
| Input size bound | `BufferLimit` of **decoded float32** (64 MiB) | none: the ring is the bound |
| Cost of opening | the whole decode | a header |
| Blocking | synchronous, by design | async surface; genuinely non-blocking only when the stream's own `ReadAsync` is |
| Ends at | the buffer's frame count | the decoder's end of input |

**`Load` decodes into an `AudioBuffer` and bounds the decode, not the input.** The limit is
`DefaultBufferLimit` (64 MiB) of **float32 samples**, which is 2 min 55 s at 48 kHz stereo and 3 min
10 s at 44.1 kHz - against a compressed source under 3 MB for the same duration. Bounding the decoded
size rather than the compressed bytes is the honest measure, because the decoded size is the memory
the limit is protecting: a 3 MB MP3 that decodes to 100 MB must be refused, and a 40 MB WAV that
decodes to 40 MB must not be.

**An over-long or endless stream makes `Load` throw, and the message must name `OpenAsync` as the
remedy.** "Too large to buffer" on its own is a dead end: the first person to `Load` a live stream
waits three minutes and then reads a limit with no next step. So the failure is
`AudioFormatException.TooLargeToBuffer(limit)`, whose message says what the limit is, what the stream
reached, and that `OpenAsync` plays a stream of any length without holding it.

**`OpenAsync` is the streaming path, and it is where a non-seekable stream is first-class.** A provider
that can stream implements `IAudioStreamProvider`; one that cannot still answers, by decoding fully
through `Create`, so `OpenAsync` never fails on a format `Load` can read. `IsStreamed` then reports
what actually happened, which is why the call is named after the request and the property after the
fact.

**Ownership of the stream is a decision, not an accident.** `Load` never retains the stream and never
disposes it. `OpenAsync` retains it, so `OpenAsync` **takes ownership** and the clip disposes it;
`AudioLoadOptions.LeaveOpen` opts out for a caller with a stream it means to keep - the same rule
`StreamReader` documents, and the alternative (the clip borrowing a stream the caller may dispose) is
the use-after-dispose that a player skipping tracks quickly would hit.

The options types, which are small enough to state rather than describe:

```csharp
public interface IAudioFormatOptions { }

// The load's own knobs, and the base of every format's options.
public class AudioLoadOptions : IAudioFormatOptions
{
    public bool LeaveOpen { get; init; }                  // OpenAsync only
    public bool ScanForDuration { get; init; } = true;    // Load only
}

public sealed class WavOptions : AudioLoadOptions { }      // no settings yet; it declares WAV

public sealed class RawPcmOptions : AudioLoadOptions
{
    public required int SampleRate { get; init; }
    public required int Channels { get; init; }
    public required RawPcmEncoding Encoding { get; init; }
    public long SkipBytes { get; init; }                  // a capture format with a header of its own
}

public enum RawPcmEncoding { Int8, Int16, Int24, Int32, Float32 }
```

`WavOptions` carries no settings today and exists for one reason: **a caller can declare WAV**, which
is what a file with a damaged or unusual RIFF header needs, and it is the place a WAV setting arrives
when one does, rather than a constructor change later.

**Format options derive from `AudioLoadOptions`, and a bare one is not a declaration.** `LeaveOpen` and
`ScanForDuration` are properties of the *load*, so a format's options have to carry them; inheriting
them is the one arrangement where `Load(stream, new WavOptions { ScanForDuration = false })` works
without a second parameter. The consequence is a rule the factory applies: a declaration is an options
type that names a format, so **when the options are exactly `AudioLoadOptions`, the factory asks
`CanDecode(header, null)`** - the byte test runs, and the options are still passed to `Create`, which
is where a provider that cares about `ScanForDuration` reads it. Without that rule, the one options
object every caller reaches for first would be a declaration no provider accepts, and
`Load(stream, new AudioLoadOptions())` would fail as options-not-understood.

**`Dispose` must not block, and that is why it closes the stream.** A streamed clip's feeder is the
only thread allowed to touch the decoder, and the feeder block-waits inside `Stream.Read`. .NET cannot
interrupt a synchronous read - no token, no timeout, no `Thread.Abort` - so a `Dispose` that waited for
the feeder would wait for the network. It does not wait: it closes the source (unless `LeaveOpen`),
which is the one operation that aborts a blocked read, and the feeder ends on the resulting exception.
**With `LeaveOpen = true` the caller holds the only lever**, and the documentation says so in those
words rather than in a footnote.

That is also the honest limit of `OpenAsync`'s name, and it is documented next to `LeaveOpen`: the
method is genuinely non-blocking only if the stream's own `ReadAsync` is. `Stream`'s base
implementation blocks a pool thread, so a `FileStream` or a `NetworkStream` behaves well and an exotic
stream may not - and live network audio is exactly the case where it matters. **Internal awaits use
`ConfigureAwait(false)`**, so decoding never returns to the caller's thread by accident; only the
caller's own `await` resumes on whatever context it started from. The upgrade - a feeder using
`ReadAsync(ct)` so the token itself aborts a read - is deferred and named in `What this must not
preclude`, because it buys cancellation at the cost of an async state machine in the one path that
deliberately blocks.

**Rejected:** making `Load` lazily stream a seekable stream (a "zero-copy wrap"), which would make
`IsStreamed == false` a lie, hand the caller's `FileStream` lifetime to the clip, and buy nothing for
the short sounds `Load` exists for; and making `OpenAsync` buffer a non-seekable stream, which would
make it `Load` with a different name (and D5 says why even `Load` no longer does that).

### D8. `AudioClip` is the resource: the surface, and one honest new null

Everything the brief lists is in the shape above, and four of the members carry a consequence worth
stating rather than listing.

- **`Duration` is `TimeSpan?`, and that is a source-compatibility break.** Every existing caller
  writes `clip.Duration.TotalSeconds` and stops compiling. It is accepted, because the alternative is
  a number that is wrong: a streamed clip with no Xing header cannot know its length, and the one
  thing worse than a progress bar with no maximum is a progress bar with a wrong one. A consumer that
  does not want to think about it writes `clip.Duration ?? TimeSpan.Zero`. This is the first
  source-breaking change in the audio feature's history and D15 records it as such rather than
  pretending the port's "source-compatible" claim still holds.
- **`CanSeek` is not a UI affordance, it is a decoder fact.** A decoded clip can always seek: the
  buffer is a random-access array and seeking is a new source at an offset. A streamed clip can seek
  only if its input can, because a decoder has one position and no way to go back. So a streamed clip
  over a `NetworkStream` is **single-use**: it plays once, and starting it again throws rather than
  playing silence or garbage. `CanSeek` is what lets a UI disable a scrubber *before* the user drags
  it, which is the only way that refusal is not a surprise.
- **`IsStreamed` decides which node the facade builds**, so it is public and it is the truth about the
  clip rather than about the call that made it.
- **`IDisposable` gives the type the lifetime its own remarks deferred.** `AUDIO.md` §3 and
  `AudioClip`'s remarks now say a clip owns nothing, that its samples live as long as the process, and
  that **a later version makes a clip disposable for the streaming case** - this is that version. The
  ownership rule those sentences state survives intact: the application owns the clip, the engine owns
  the voices, and disposing a *voice* is what stops a sound. What changes is that disposing a clip is
  now a call that exists, so disposing one while a voice plays it is a use-after-free rather than a
  stale sound - worth saying plainly in the documentation rather than discovering. A clip releases its
  buffer's native memory, and a streamed one releases its decoder and the stream it owns (D7).

**`AudioFormat`** is `readonly record struct AudioFormat(int SampleRate, int Channels)`, and
`SampleRate` and `Channels` stay on the clip as forwards to it. Deleting them would break every
caller for no gain, and keeping both is free because a struct property reads the same field twice.

**`Format` is known before a sample is read**: for WAV from `fmt `, for MP3 from the first frame
header, and both before any decoding. That is what lets an application size a ring, pick a
resampler or refuse a 7.1 file without touching the payload.

### D9. The facade picks the node; the caller gets the same `Voice`

`AudioEngine.Start` branches once, on `clip.IsStreamed`:

```csharp
IAudioNode source = clip.IsStreamed
    ? new StreamSourceNode(context, clip.Decoder)
    : new AudioBufferSourceNode(context, clip.Buffer) { Loop = loop };
```

and everything above that line is the same two nodes, the same gain, the same `Voice`, the same
`Pause`/`Resume`/`Stop`/`Position`/`Volume`/`AddFinishedHandler`. That is the whole point of the
uniform API: a caller that has a streamed clip writes the identical code and only `CanSeek` and
`Duration` read differently.

**Pause is where the two nodes genuinely differ, and the streamed case is the easier one.** A decoded
voice pauses by fading the gain and stopping the source, then resuming with a new source at the
remembered offset. A streamed voice **parks**: the node stops consuming the ring and outputs silence
without advancing, the feeder fills the ring and then blocks on "there is room", and resuming picks up
exactly where the read position stopped. No decoder seek, no lost audio, and it works on a
non-seekable stream.

**`Position` is the one member whose rule differs, and it must.** A decoded voice's position is a
clock estimate, and `AUDIO.md` says so; a streamed voice's position is **frames actually consumed**.
The difference is not pedantry: when an underrun stalls the feeder the clock keeps running past the
audio, and a progress bar driven by the clock would keep moving while nothing is heard. So the
streamed node counts the frames it handed to the graph, and `Position` is that count plus the seek
anchor. A decoded clip is unaffected, and the two clocks never meet because one clip is one or the
other.

**A streamed clip has one voice at a time.** The decoder has one position; two voices over one decoder
would interleave two reads. `Start` on a clip whose streamed voice is still live throws
`InvalidOperationException`; `Play` (fire and forget) is unaffected. After the voice ends, `Start`
works again if `CanSeek` (the decoder rewinds), and throws if it does not, because the stream is
spent. That is the "single-use unless it can seek" rule, made explicit at the call rather than
discovered as silence.

### D10. Streaming decode is a second, optional interface, and one node in the graph

```csharp
public interface IAudioStreamProvider
{
    IAudioStreamDecoder OpenAsync(
    Stream stream, string? extensionHint, IAudioFormatOptions? options, CancellationToken ct);
}

public interface IAudioStreamDecoder : IDisposable
{
    AudioFormat Format { get; }
    TimeSpan? Duration { get; }
    AudioTags Tags { get; }
    string Codec { get; }
    bool CanSeek { get; }
    int Read(Span<float> destination);   // frames written, interleaved
    void Seek(TimeSpan position);
}
```

Four members are additions to the brief's sketch - `Duration`, `Tags`, `Codec` and nothing else -
because the decoder is the **only** thing that has read the header, and making the clip ask a second
object for facts the decoder already holds would be a second failure point for one `Read`. `Read`
writes *interleaved* floats because that is what a decoder produces; deinterleaving is the node's job,
once per quantum, which is the same division the sinks already use.

**`OpenAsync` promises nothing about seeking**, and that is deliberate: it is handed the same prefix
stream `Create` would get, whose `CanSeek` matches the source (D5). Requiring a seekable stream would
exclude exactly the input streaming exists for, and a decoder that needs to look ahead can report that
through its own `CanSeek` rather than refusing the open. The cancellation token is not decoration
either: without it, opening a live stream that never delivers its first bytes is a task nobody can
abandon.

**`StreamSourceNode` is public and takes the decoder.** It is a source node: no inputs, one output,
`Start(when)`/`Stop(when)`, an `Ended` event raised on the render thread exactly as
`AudioBufferSourceNode` raises it, `FramesPlayed`, `Underruns` and `IsBuffering`. Public because it is
the seam a video layer needs - a demuxer's audio track is an `IAudioStreamDecoder` and nothing else -
and because a test builds one over a synthetic decoder with no file at all.

**It borrows the decoder; the clip owns it.** The `AudioBufferSourceNode` does not own its
`AudioBuffer` either, and the rule is the same one: whoever created the resource disposes it. For a
streamed clip that is the clip, which is why `Voice.Dispose` stops the feeder without touching the
decoder and `AudioClip.Dispose` disposes the decoder - and closes the stream it owns (D7), which is how
a blocked read is aborted.

**The ring is bounded, and underrun is silence plus a counter.** A single-producer/single-consumer
ring of float blocks - 1024 frames each, capacity 0.5 s at the clip's rate, about 176 KB for stereo -
with one atomic write index and one atomic read index and acquire/release ordering. The render thread
reads; when fewer than 128 frames are available it plays what is there, **zeroes the rest**, and
increments a counter. It never waits, never spins and never allocates. A partial quantum is the right
choice over dropping the block: a 40-frame gap at 44.1 kHz is 0.9 ms and inaudible, while a dropped
quantum is a click.

**The node resamples, because the clip's rate is not the context's.** A 48 kHz MP3 in a 44.1 kHz
context must sound the same as a 48 kHz WAV in one, which is `AudioBufferSourceNode`'s job for a
buffer and therefore this node's job for a stream: the same interpolation, in the same place, and the
same open question about whether linear is enough (the graph plan leaves resampling quality open for
the buffer source, and this node inherits the answer rather than inventing a second one).

**The feeder is a dedicated thread, one per streamed clip**, named after the format
(`Kolvir audio decode (MP3)`), background, and it is the only thread that touches the decoder. It
fills while there is room, block-waits on the ring's space event when there is not, and checks a stop
flag between blocks, so a stop is bounded by one decoder call rather than by a poll interval. **It
starts on play, not on open**: `OpenAsync` has read a header and allocated a ring, and starting a thread
for a clip nobody plays would spend a thread on the common "load a track then do nothing" case.

**It is not a `ThreadPool` work item**, for four reasons in order of weight:

1. It **block-waits** - on ring room, and inside `Stream.Read` - and a parked pool thread starves a
   pool that re-ramps on the order of hundreds of milliseconds. The pool is for work that yields, not
   for work that has a network on the other end.
2. **The single-threaded decoder invariant is checkable only when the thread has an identity.** "Only
   this thread touches the decoder" is assertable with a thread id on a dedicated thread; on the pool
   the same statement is "only this work item", which is not the same claim and cannot be tested.
3. Decode is **bulk background work** that wants `BelowNormal` where the platform honours it, and a
   pool thread has no priority of its own.
4. Its **lifetime is the clip's**, not a work item's: it exists from first play until the clip is
   disposed or its stream ends, which is longer than any sensible work item and shorter than the
   application.

**Disposing a voice signals the feeder and does not join it.** The render thread must not wait for a
decode, and the thread that owns the UI must not either, so the stop flag is set and the ring's event
is signalled; the feeder notices between blocks. If it is parked inside a read that never returns, the
thread outlives the voice until that read does - which is why `AudioClip.Dispose` closes the source
(D7) rather than hoping the feeder notices, and why closing is the only abort there is.

**Seek is a command, not a cross-thread call.** `StreamSourceNode.Seek` posts to the context's command
ring; the render thread applies it at the next quantum boundary by (a) publishing a seek request to the
feeder, (b) zeroing its read position, and (c) playing silence until the ring is refilled. The feeder
performs the actual `Seek` and flushes the ring, so the decoder remains single-threaded. The
consequence, stated rather than hidden: **a seek is followed by a short gap** - the refill time - and a
player that pauses, seeks and resumes hides it entirely. That is a better trade than seeking on the
render thread, which is the one place a decoder call must never happen.

**`StreamEnded` is the decoder reporting end of input**, after the ring has played out. It is not
inherently "early": a stream that ends where its header said it would ends there too, and the
difference between that and a truncated file is not something the decoder can see. A decode failure
is different: `Faulted`, with the provider's message, and it is not an end of stream.

**This is the node the video plan reserved.** `AUDIO-GRAPH-PLAN.md`'s last item asks for "a lock-free
ring of float blocks the demuxer fills, an underrun counter rather than a stall, and an atomic
reposition for a seek"; that is this node, and building it serves both features. It also means
`MediaStreamAudioSourceNode` stays refused (`AUDIO-GRAPH.md` section 7) while the capability it points
at - a source over a stream - exists under a name that describes it.

### D11. What a player needs beyond the graph, and one rule kept from today

**`Voice.Seek(TimeSpan)`** mirrors `ImageData.Seek`: it clamps to `[0, Duration]` - to zero and no
further when the duration is unknown - and it is a no-op when the clip cannot seek rather than an
exception, because the alternative is that a slider event throws on a network stream. For a decoded
clip it is fade-and-restart at the offset, reusing exactly the machinery `Resume` uses, so a seek and
a resume cannot disagree. For a streamed clip it is D10's command. `Voice.CanSeek` is the question a
UI asks before it enables the slider.

**Buffering is polled, not notified.** `Voice.IsBuffering` and `Voice.Underruns` are two reads of an
`Interlocked.Read` on the UI thread. An event per underrun would flood `Application.BeginInvoke` at
344 a second during a stall, and the thing that wants to know is a progress bar that is already
polling. `IsBuffering` is true when the node has played silence in the last quantum; a player shows a
spinner while it is, without needing a debounce of its own.

**The finished reason, and the rule that keeps it honest.** `PlaybackEndReason` has four values and
`Voice.EndReason` is null until the voice ends, so a handler can read it:

| Reason | When |
|---|---|
| `Completed` | a decoded clip reached the end of its buffer |
| `StreamEnded` | a streamed clip's decoder reported end of input, after the ring played out |
| `Faulted` | the decoder threw mid-playback; `Voice.Failure` carries its message |
| `Stopped` | the application called `Stop()` |

**`Stopped` never reaches a finished handler**, and that is deliberate: `AUDIO.md` and
`AUDIO-GRAPH-PLAN.md` D2 both say a stop raises nothing, because the caller who stopped already
knows. `EndReason` is a property, so it reports `Stopped` for anything reading state after the fact,
while `AddFinishedHandler` stays what it is - one notification, on the UI thread, for the three
reasons the caller did not ask for. `IsLost` is unchanged and is not an end reason: a lost voice did
not finish.

### D12. Format assemblies: one package per codec, and the dependency stays inside it

`Kolvir.Feature.Audio.Mp3` is the first, and it is shaped exactly like `Kolvir.Feature.WoffFonts`:
four-folder layout, `common/` only, empty platform folders, `IsAotCompatible`, a `Shared` singleton,
`AddMp3Audio()`, and `InternalsVisibleTo` for its tests. Its `ProjectReference` is
`Kolvir.Feature.Audio`, and its one `PackageReference` is the decoder.

**NLayer, checked rather than assumed.** These are the claims in the brief, verified against the
source of `naudio/NLayer` (17 files under `NLayer/`, MIT licence):

| Claim | Finding |
|---|---|
| Pure managed | **Yes.** No `DllImport`, no `LibraryImport`, no unsafe, no P/Invoke. It decodes from the MPEG specification. |
| MIT | **Yes**, `LICENSE` is MIT, © 2018 Mark Heath, Andrew Ward & Contributors. |
| No native dependency | **Yes** - a consequence of the first row. Targets `netstandard2.0` and `net8.0`. |
| No reflection | **Yes.** No `System.Reflection`, `Activator`, `Type.GetType`, `Assembly.*` or `Emit` anywhere in the package. Nothing resolves a type by name, so trimming sees the whole reachability graph from the provider. |
| Leaves the caller's stream open | **Yes.** `MpegFile(Stream)` sets `closeStream: false`; only the file-name constructor disposes. That matches D7's ownership rule with no wrapper. |
| Float out, no byte bounce | **Mostly.** `MpegFile.ReadSamples(Span<float>)` exists in the `net8.0` asset only, and a `net10.0` consumer resolves `net8.0` over `netstandard2.0`, so the decoder reads straight into our span. Worth confirming once in `project.assets.json`, because the `netstandard2.0` asset would silently cost a copy. |

Two things the source says that the plan has to work around rather than be surprised by:

- **`MpegStreamReader.SampleCount` scans the file** when there is no Xing/VBRI header and the stream
  can seek (`ReadToEnd`). That is the duration strategy in D14 and it is why `Load` gets an exact
  duration and `OpenAsync` does not.
- **`ReadToEnd` contains `Task.Delay(500).Wait()`** in a loop guarded by `!_canSeek`. It is
  unreachable for us (the scan only runs on a seekable stream), and it must stay unreachable: it
  would block a load for half a second at a time, and the runbook's scanner cannot see it because it
  lives in a dependency. A comment at the call site says so.

**The payoff, stated as the thing to measure:** the decoder dependency lands in the format package,
so an application that plays only WAV UI sounds restores `Kolvir.Feature.Audio` and nothing else. The
check is not an assertion: `dotnet publish` the demo with and without `AddMp3Audio()` and compare the
published file list, and read the two packages' `.nuspec` dependency groups - `NLayer` appears in
`Kolvir.Feature.Audio.Mp3`'s groups and in no other package's.

**`IsAotCompatible` and the trimming claim are checked by publishing, not by a unit test.** A unit
test can assert that `AudioClipFactory.Providers` contains the MP3 provider; only
`dotnet publish -p:PublishAot=true` on the sample can assert that the trimmer kept it and that a
decoded file still decodes. That publish check is a stage-2 deliverable and belongs in the CI job that
already publishes the sample.

**The order after MP3**, each a package and each small because the seam is the work: **Ogg** on
NVorbis (also fully managed, also MIT), then **FLAC** (managed decoders exist, licence to be checked at
that time). **AAC/M4A has no good managed decoder** and would be native or nothing, which the policy
refuses, so it is a non-goal rather than a later stage. **Opus** is a container question before it is a
codec question and is not scheduled.

### D13. Tags: one type, filled by the provider that knows the file

`AudioTags` is the common type - `Title`, `Artist`, `Album`, `AlbumArtist`, `TrackNumber`,
`DiscNumber`, `Year`, `Genre`, `Comment`, `Composer`, `Artwork` - never null, possibly empty,
`Empty` as the singleton for a file with none. It is a class with init-only properties rather than a
record struct, because most of its members are null for most files and a struct would carry all of
them by value.

Two providers fill it:

- **ID3v2 from the MP3 provider.** This is real parser work and the plan says so before someone
  budgets a day for it: v2.2 (three-character frame ids, `PIC`), v2.3, v2.4 (sync-safe frame sizes,
  the extended header, the unsynchronisation flag, the footer), text encodings 0 through 3 - ISO-8859-1,
  UTF-16 with a BOM, UTF-16BE without one, UTF-8 - and `APIC`, which carries a MIME type, a picture
  type byte, a description in whichever encoding the frame declared, and the artwork bytes. Plus ID3v1
  in the last 128 bytes as a fallback for a file with no v2 tag. **A music player's UI is largely made
  of this**: the window is a title, a line of artists, an album, a track number and a square of
  artwork, and every one of them is a frame.
- **`LIST/INFO` from the WAV provider**: `INAM`, `IART`, `IPRD`, `ICMT`, `ICRD`, `IGNR`, `ITRK`, each a
  NUL-terminated string in the file's code page, mapped onto the same fields.

**Artwork is bytes, and the image package decodes it.** `AudioArtwork` carries `MimeType`,
`PictureType` and `ReadOnlyMemory<byte> Data` - the encoded JPEG or PNG as the file contains it - and
`IImageDataFactory.LoadFromBytes(artwork.Data.Span)` turns it into something a control draws. The
audio package therefore gains no image dependency, and the one format sniffer the library already has
is reused instead of a second one being written badly. Whether a convenience helper belongs in the
sample (open question 5) is a different question from where the bytes live.

**Tags are available for a streamed clip**, because a tag that precedes the audio is in the header the
decoder has already read. That is why `Tags` is on `IAudioStreamDecoder` and not only on
`AudioClipData`.

**Nothing writes tags.** Reading is the feature; editing is a different package.

### D14. Duration: exact where it is knowable, null where it is not, and never guessed

- **A decoded clip's duration is exact**, because the buffer's frame count is the duration. No
  scanning, no estimate.
- **A streamed clip's duration comes from the header**: the Xing/VBRI frame count where there is one,
  minus encoder delay and padding. A file with no such tag is measured from its own length when it can
  prove it is constant-bitrate - every frame the same size, checked by dividing evenly and by parsing
  the first, the last and a few frames between - because then the file's length over one frame's
  length *is* the frame count rather than an estimate. That is what a browser shows for such a file.
  Anything else and NLayer's frame scan would answer, which is exactly the work `OpenAsync` exists to
  avoid, so `OpenAsync` does **not** scan and the duration is `null`.
- **A live stream's duration is null and its `CanSeek` is false, and both are facts about the source**
  rather than limitations of the decoder: a source that never ends has no length, and one that cannot
  rewind cannot be seeked. That is the honest answer, not a degraded one, and it is why `Duration` is
  nullable in the first place.
- **`AudioLoadOptions.ScanForDuration`** (default true) governs `Load` and is ignored by `OpenAsync`. A
  caller loading a large VBR file who does not need the exact length can turn the scan off and get
  `null` instead of a pass over the file.

  > **Superseded.** `Load` and `ScanForDuration` are gone. Streaming never scans, so the option had
  > nothing left to govern and was removed with the buffered path.
- **Raw PCM has a duration when the source does**: the byte count is the frame count, so a file
  answers and a live stream does not - the same rule, arriving from a third direction.
- **The unknown case is tested as `MpegFile.Length < 0`**, not as `Duration == TimeSpan.Zero`.
  NLayer returns zero for unknown, and a genuinely tiny file is close enough to zero that the two
  must not be conflated.

What is *open* is not this table but what a progress bar does with a null (open question 1).

### D15. Behaviour and documents that change

`AUDIO.md` describes behaviour that must not silently change, so this is the list, each row an edit
that lands with the code that earns it.

| Document | Today | After this plan | Why |
|---|---|---|---|
| `AUDIO.md` §1 "Not in this feature ... streaming music with seek" | out of scope | in scope: a stream may be played without being held, and a seekable one may be seeked | this document |
| `AUDIO.md` §1 "If music playback arrives it arrives as playback of whole decoded clips first" | the only model | whole-file is the default and streaming is the second call on the same API | D7 |
| `AUDIO.md` §3 `Load` throws on a stream it cannot read | unchanged | unchanged, and the failure is now `AudioFormatException` naming the provider rather than `InvalidDataException` | D6 |
| `AUDIO.md` §3 API sample: `audio.Load(stream)` | the only way to load | `Load` for a whole file, `LoadFromPath`/`LoadFromBytes`, and `OpenAsync` for a stream that is not held; the options argument is how a headerless format is declared | D4, D7 |
| `AUDIO.md` §3 API sample: `clip.Duration` | non-null `TimeSpan` | `TimeSpan?` - **a source-compatibility break** | D8 |
| `AUDIO.md` §3 "The application owns the clip; the engine owns the voices" | the clip owns nothing, is not disposable, and a later version will be disposable for streaming | **the forward-looking half becomes current**: a clip is disposable and owns its buffer, or a stream for a streamed clip; the ownership rule itself is unchanged | D8 |
| `AUDIO.md` §3 "`Finished` ... says that playback ended" | no reason | `EndReason` says why, and `Stop` still raises nothing | D11 |
| `AUDIO.md` §6 "`common/` ... WAV decoding" | a reader in the core package | the seam, the WAV *provider* and the raw PCM provider in the core package; a compressed format is its own package | D3, D12 |
| `AUDIO.md` §8 "WAV in managed code first ... Vorbis/MP3 later, as vendored single-file decoders in this package" | vendored, in this package | a format package with one managed NuGet dependency, not vendored and not in this package; the principle (no native, no media framework) survives | D12 |
| `AUDIO.md` §8 "No third-party audio library" | absolute | unchanged for engines and native code; a **managed decoder is a format package's dependency**, not the feature's | D12 |
| `AUDIO.md` §10 risks | platform noise is the risk | add: compressed-seek granularity, and decode cost measured on the feeder rather than the render thread | D10, risk 1 |
| `AUDIO-GRAPH.md` §5 node table | sixteen nodes | seventeen: `StreamSourceNode`, with its `Ended`-on-the-render-thread contract | D10 |
| `AUDIO-GRAPH.md` §7 "what is not here" | `MediaStreamAudioSourceNode` has no analogue | unchanged, and now demonstrably different from a streamed file: a file is not a capture device | D10 |
| `AUDIO-GRAPH-PLAN.md` "What this must not preclude" item 4 | a reserved streaming seam | built: the item becomes `StreamSourceNode` | D10 |
| `AUDIO-GRAPH-PLAN.md` Non-goals, "decoding a URL or a live stream with seek ... unchanged by this plan" | unchanged | superseded for a file `Stream`; still true for a URL and a capture device | this document |
| `TESTING-RUNBOOK.md` "Deterministic tests" | a rule | unchanged, and now it covers a decoder: a test drives `Read` on its own thread | D10, D16 |

**Is the surface source-compatible?** No, in exactly one place: `AudioClip.Duration` and
`Voice.Duration` become `TimeSpan?`. Everything else is additive - `AudioClip`'s disposal (adding
`IDisposable` breaks nothing that compiles), the options overloads, `LoadFromPath`/`LoadFromBytes`,
and `OpenAsync`/`OpenFromPathAsync`, none of which takes a member away. The existing `Load(Stream)`
signature is untouched, which is also why the `extensionHint` never appearing on it is not a break:
it was never there. This is recorded rather than softened because a consumer who upgrades needs to
know the one line that will fail, and the alternative - a duration that is zero or wrong - is the
failure this feature exists to avoid.

### D16. Deterministic tests: decode on the calling thread, and one golden file that is reviewed once

`TESTING-RUNBOOK.md`'s rule is that a test must not depend on how fast the runner is, it names
`Thread.Sleep`, `Task.Delay`, `Thread.SpinWait` and a wall clock in a condition, and
`TestTimeRuleTests` fails the build on them under `tests/`. A decoder feeding a realtime ring is the
most likely place anyone writes one, so the plan is explicit about how each test avoids needing to:

- **The feeder is a constructor choice, not a fixed behaviour.** `StreamSourceNode` takes its feeding
  mode internally: production passes "start a thread" - and it starts on play, not on open (D10) - and
  a test passes "not yet" and calls `Fill()` between quanta itself. That is the same trick the graph
  plan already uses for its manual pump (`AUDIO-GRAPH-PLAN.md` D21) and it is why no test in either
  suite starts a thread.
- **The ring is tested single-threaded.** It is a plain class with no audio in it and no dependency
  on the graph: write, read, wrap, overflow refused, underflow counted. Every property the render
  thread relies on is asserted without a thread existing.
- **The node is rendered by an offline context.** `RenderQuantum` gives the test one quantum at a
  time, so "the ring had three frames" becomes an exact assertion on four values and a zero.
- **Synthetic decoders make the arithmetic exact.** A decoder whose frame *n* is *n* proves that a
  seek lands where it says; a decoder that refuses to produce frames proves an underrun is silence
  plus one count and not a stall; a decoder that throws proves `Faulted`. None of them touches a file.
- **An endless stream is tested by its ending, not by a timeout.** A synthetic stream that yields
  silence forever is handed to `Load`, which reaches its decoded-size bound and throws; the assertion
  is on the exception and its message naming `OpenAsync`, and the test would *fail* rather than hang
  if the bound were not enforced. A stream that never delivers its first bytes is the other half, and
  it is asserted with a cancellation token the test cancels - no clock, no wait.
- **The MP3 golden file is a characterisation test and says so.** A one-second file decoded to stored
  samples locks the decoder's output so a dependency upgrade that changes it is visible rather than
  audible. It proves *stability*, not correctness. Correctness is the analytic assertion beside it: a
  440 Hz tone's fundamental is in the 440 Hz bin, which is the claim a reviewer can check.
- **Nothing asserts a duration or a rate.** Both are wall-clock measurements wearing a domain
  vocabulary, and they are what the scanner cannot see.
- **No test opens a device**, and no test starts a real feeder thread. What the decoder costs on a
  real machine is measured on the demo page and recorded against the format, the way
  `AUDIO.md` section 7 records the platform halves.

**The one thing outside our code:** NLayer's `ReadToEnd` contains `Task.Delay(500).Wait()` in a branch
that is unreachable for a seekable stream, which is exactly why D14's duration rule is "scan only when
the stream can seek". The scanner cannot see a dependency, so the rule is enforced by the call site:
one place calls the duration property, it documents why the stream must be seekable, and the
non-seekable path never reaches it.

## Rejected, in one table

Everything argued against, one line each, so a reviewer sees the roads not taken without reading the
decisions again.

| Rejected | Why |
|---|---|
| Claiming a format by file extension | a stream has no name, and the MP3 whose first bytes are an ID3v2 tag cannot be recognised by a name either (D5) |
| A process-wide provider registry with a static `Add` | two tests in one process share it, registration runs whether or not anything wants it, and trimming can no longer see what is reachable (D4) |
| A provider that returns its own `Formats` list, or a second `AddAudio()` for formats | two places to say what this application can read, and the second one can only disagree with the first (D3) |
| Requiring `Kolvir.Feature.AssetLoading` to load a file | a loader is a URI-to-bytes service; decoding is not its job, and an application with no assets still plays a file it opened itself (future work below) |
| WAV as a special path outside the provider list | two ways to load a file, which is the one thing the user's sentence rules out; the image side's reason for a fallback does not apply (D3) |
| Whole-file decode as the only option | a five-minute stereo MP3 becomes 100 MB of samples, and a player cannot seek in a file it has not got (D7) |
| Any decoder that drags a native binary into the feature | `AUDIO.md` §8's rule, unchanged: a native blob in the deliverable is what Media Foundation and FFmpeg are, and the format package is where that rule is easiest to break (D12) |
| A public `AudioClip` constructor so a provider can return a clip | a clip without an engine has a `Play` that can only throw, or an engine smuggled in through options (D2) |
| `Load` wrapping a seekable stream without decoding it | `IsStreamed == false` would be a lie and the caller's stream would outlive the call (D7) |
| `Duration` falling back to zero when unknown | that is what NLayer does, and it is why a progress bar would be wrong instead of absent (D14) |
| Buffering a non-seekable stream in `OpenAsync` | that is `Load` with a different name, and the case `OpenAsync` exists for is the one it would refuse (D5, D7) |
| Copying a non-seekable stream into a `MemoryStream`, as the image factory does | right for a finite image, fatal for a live stream: three times the memory, and the first sample not until the stream ends - which may be never (D5) |
| A synchronous `Open`, with an `Async` variant beside it | opening reads the stream to learn `Format`, so the blocking version is the one a UI thread would pick by accident while the async one exists and is right (D4, D7) |
| An `extensionHint` parameter on `Load`/`OpenAsync` | a stream has no name, and offering the parameter is offering the belief that a name decides (D1, D5) |
| Letting each provider compose `CanDecode` for itself | the composition is the rule - `?:`, never `&&` - and a provider that re-derives it is a provider that can get it wrong (D1) |
| An event per underrun | 344 a second during a stall, through `BeginInvoke`, for a progress bar that is polling anyway (D11) |
| Raising `Finished` on `Stop()` so `EndReason` is uniform | `AUDIO.md` and the graph plan both say a stop raises nothing, and the caller who stopped already knows (D11) |
| Seeking a compressed stream to an exact sample | an MPEG layer III frame is 1152 samples and the bit reservoir spans frames; one frame is the honest granularity (risk 1) |
| Decoding on the render thread | the one place in the program that must not do real work; the feeder exists so it never does (D10) |
| A `PlaybackRate` on `Voice` | the graph has it on the source node; promoting it to the facade asks what it means on a ring, which is open question 3 |
| Implementing AAC/M4A | no good managed decoder; the alternatives are native (refused) or a hand-written codec (not a plan) (D12) |
| Vendoring the decoder's source into the format package | a 17-file package with its own tests and release notes is not a "single-file decoder", and a copy we do not update is a CVE with a startup date (D12) |

## Future work: the `AssetLoading` adapter

**Superseded in shape.** The transport split
([ASSET-TRANSPORT-SPLIT-PLAN.md](ASSET-TRANSPORT-SPLIT-PLAN.md)) removes `IAssetLoaderFactory`, so the
fused adapter sketched below is not the shape to build: audio arrives as an `IAssetDecoder<AudioClip>`
in `Kolvir.Feature.AssetLoading.Audio` plus the HTTP transport, and `AddHttpAudioLoading()` is the
one-call form. The paragraph after the sketch is what still holds - the transport hands over a stream,
`OpenAsync` sniffs it, and a wrong extension costs nothing. The sketch is kept as the record of the
argument that got there.

Not in this plan, and deliberately not a prerequisite for any stage in it. The shape, so nobody has to
invent it later:

```csharp
public sealed class AudioAssetLoaderFactory : IAssetLoaderFactory<AudioClip>
{
    public AudioAssetLoaderFactory(IAudioEngine audio, IReadOnlySet<string> extensions);
    public bool TryCreateAssetLoader(string uri, [NotNullWhen(true)] out IAssetLoader<AudioClip>? loader);
}
```

One registration in the split's terms - `services.AddHttpAudioLoading()` - and the manager's
`LoadAsync` returns a `Task<AudioClip>`, exactly as the image integration returns `Task<ImageData>`.
The decoder opens the URI's stream and calls `OpenAsync` - the async entry point is what a loader was
missing - so the bytes are still sniffed: **the extension routes the request and never decides the
format**, which is the distinction that keeps this adapter consistent with D5. An asset router that
has a URI and no bytes has nothing else to match on, and a wrong extension costs a decoder that then
refuses a file it cannot decode - not a file decoded by the wrong parser.

## Non-goals

Named so a reader knows these were decided against rather than forgotten.

- **A player.** No playlist, no queue, no shuffle, no next-track policy, no volume slider widget, no
  media keys, no system transport integration. This plan is the surface a player is *written with*.
- **Recording, capture, MIDI.** Unchanged from `AUDIO.md` §1.
- **A URL, an HTTP stream, or a scheme of our own.** `OpenAsync` takes a `Stream`. Fetching one is the
  application's job, or `Kolvir.Feature.AssetLoading.Http`'s; the audio package will not grow an
  `OpenAsync(string url)`.
- **Editing or writing tags.** Reading them is the feature.
- **AAC/M4A, WMA, ALAC, Opus.** No good managed decoder for AAC, and the rest are not scheduled; the
  seam makes each one a package later rather than a change here.
- **Any native decoder**, including the ones each platform ships. `AUDIO.md` §8 already refused this
  for the feature, and a format package is where it would creep in.
- **Gapless playback** (open question 2), and **crossfade** with it.
- **Playback rate and repeat-one on a streamed clip** in v1 (open question 3).
- **`Voice.PlaybackRate`, `Voice.Loop`-as-a-property, and any other promotion of source-node members**
  to the facade. `loop` is already a `Start` parameter; the rest is one node away.
- **RF64/BW64/W64 and WAVs over 4 GB.** A RIFF file longer than four gigabytes is a music-length
  production file, and D14's honest `null` duration is a better answer than a speculative chunk
  reader. The WAV provider refuses them by not claiming them, which names the fact.
- **Sample-accurate seek on compressed input** (risk 1, open question 4).
- **Artwork editing, an artwork cache, or a thumbnail queue.** `AudioTags.Artwork` is bytes, and an
  application that wants a 64×64 thumbnail decodes it once, itself, outside any callback.
- **Decoding below the graph's rate.** A 48 kHz MP3 into a 44.1 kHz context is resampled by
  `AudioBufferSourceNode` for decoded clips, and by the stream node for streamed ones, at the graph's
  one quality. There is no resampler choice here (the graph plan already refuses more than one).
- **An `OfflineAudioContext` export path** - rendering a streamed clip to a file is a plausible next
  feature and is not this one; the seam makes it a driver question rather than a decoder question.

## Open

Genuinely undecided, each with what would settle it.

1. **How a null duration is presented.** A player's progress bar wants a maximum. The options are an
   indeterminate bar, a background scan that fills `Duration` later with a notification, or a
   bitrate estimate from the file's length and the first frame's bitrate marked as an estimate.
   Settled by: measuring the scan on a 100 MB VBR file on each platform (it is a header walk, so the
   number may be small enough to do at `OpenAsync` after all), and by deciding whether the notification
   is worth a `DurationChanged` member on a type that is otherwise immutable.
2. **Whether gapless playback is in scope.** A gapless-encoded pair needs the encoder delay and
   padding either honoured or trimmed, and the ring needs the next stream's first frames before the
   previous one ends. We will *have* the numbers after D13 (`LAME` tag, Xing frame count), so this
   becomes a scheduling question rather than a research one. Settled by: a demo with an album rip and
   a decision about whether the seam between two clips is the feature or the application's problem.
3. **Whether `loop` and playback rate work on a streamed clip in v1.** Looping a stream is not
   impossible - at end of input, seek to zero and keep feeding - but the boundary is a gap unless the
   start of the file is held in a second buffer, and a rate change makes consumption and production
   rates diverge, which is a second ring policy. The leaning is to refuse both explicitly: `Start`
   with `loop: true` on a streamed clip throws, rather than looping badly. Settled by: whether any
   player needs repeat-one on a streamed track, which is a question about the sample and about
   whoever writes the first player.
4. **Seek granularity on a compressed stream.** One MPEG frame is 1152 samples - 26 ms at 44.1 kHz -
   and NLayer seeks to the preceding frame and decodes forward. Whether `Seek` should promise "within
   one frame" or "as close as the container allows" is a documentation question with an API
   consequence. Settled by: measuring NLayer's landing position against the decoded reference for a
   set of positions, and by whether any UI cares about 26 ms. A decoded clip is sample-exact either
   way, so the answer only constrains streamed clips.
5. **How artwork is exposed.** The leaning is bytes plus `IImageDataFactory`, which is D13. What is
   open is whether a cap belongs on `AudioTags.Artwork` (a file can carry megabytes of pictures, and
   `AudioTags` is otherwise a small object) and whether a `Picture`-returning convenience belongs in
   the sample. Settled by: the demo's player page, which is the first consumer, and by what it has to
   write to put a cover on screen.
6. **Whether `OpenAsync` should accept an expected length.** A network stream knows its
   `Content-Length` and its first frame's bitrate, which is enough for an estimate; a `Stream` from a
   file can be measured. Whether that estimate belongs in the API or in the caller's arithmetic is
   undecided.
   Settled by: whether the AssetLoading/HTTP adapter (above) lands, because that is where the length
   is known and where an estimate would be honest.
7. **The ring's depth.** 0.5 s is a guess with a memory number attached (176 KB stereo). Deep enough
   that a slow decode is absorbed, shallow enough that a seek's silence stays short. Settled by:
   counting underruns on each platform with a real MP3 on a loaded machine, which is a demo-harness
   measurement and not a unit test.
8. **Whether `AudioClip` should refuse disposal while a voice is live**, rather than documenting it
   as the application's mistake. A reference count is cheap in the right place (voices are created and
   disposed on the UI thread, so no render-thread counter), and it turns a use-after-free into a
   no-op. Settled by: whether a `Dispose`-during-play appears in a sample or a bug report, and by how
   much the leak it would introduce matters.

## Staging, and roughly how large

Each stage ships, leaves the package usable, and is independently reviewable. Sizes are production
code then test code, estimates from the shape of the work.

| # | Stage | What proves it | Size |
|---|---|---|---|
| 0 | **The seam.** `IAudioFormatProvider` and the `AudioFormatProvider` base, `AudioFormat`, `AudioTags`/`AudioArtwork`, `AudioClipData`, `AudioFormatException` (including `OptionsNotUnderstood`), `IAudioFormatOptions`/`AudioLoadOptions`, `WavOptions`/`RawPcmOptions`, `AudioClipFactory`, `AudioBuffer`'s public constructor, `WavAudioFormatProvider` replacing the static reader, `RawPcmFormatProvider`, `AddAudio()` registering both, `IAudioEngine.Load` delegating, the decoded-size bound and its message. No new format, no streaming. | the existing WAV suite passes unchanged; a factory built with **no** providers refuses a WAV, which is the test that WAV came from the list; two factories in one process see different providers; a provider that throws in `CanDecode` does not fail the load; a claiming provider that throws does not fall through (the second provider is never asked); a non-seekable source decodes identically to a seekable one; the raw PCM fixture proves the declared path - `CanDecode` true with `RawPcmOptions`, false with another provider's options, false with none; a WAV handed `RawPcmOptions` reaches nobody and fails as options-not-understood; a live-style endless stream makes `Load` fail cleanly naming `OpenAsync` rather than hang; a WAV named `track.mp3` decodes as WAV, and its mirror - an MP3 named `alarm.wav` decoding as MP3 - arrives with the provider that makes it possible | ~750 / ~450 |
| 1 | **The clip as a resource.** `Format`, nullable `Duration`, `CanSeek`, `IsStreamed`, `Codec`, `Tags`, `IDisposable` and its ownership rules; `Voice.Duration` nullable; `Voice.Seek` for decoded clips; `EndReason` and `Failure`. Read-only, so nothing decodes differently. | golden WAV decode still exact; a clip disposes its buffer exactly once and never the caller's stream; `Seek` to 0.5 s of a decoded clip renders the sample at frame `rate/2` (offline render, exact); `EndReason` is `Completed` on a finished voice, `Stopped` after `Stop` with no handler, and null before either | ~400 / ~350 |
| 2 | **`Kolvir.Feature.Audio.Mp3`.** NLayer, `Mp3AudioFormatProvider` (`CanDecodeHeader` + `AcceptsOptions` + `Create`), `AddMp3Audio()`, `AudioLoadOptions.ScanForDuration`, duration from Xing/VBRI or from the scan. Tags still empty. | a checked-in 1-second MP3 decodes to stored PCM (a characterisation test, reviewed once); a 44.1/48 kHz × mono/stereo matrix; `CanDecode` on ID3v2-prefixed bytes with no frame sync in the window; MP3 accepts no options, so declaring another provider's options never selects it; an exact duration for CBR and for a VBR file with Xing, and `null` for a VBR file without it when the scan is off; a 440 Hz tone lands in the 440 Hz bin; `PublishAot` on the sample with the provider registered, in CI | ~350 / ~250, plus the dependency |
| 3 | **Streaming.** `IAudioStreamDecoder`, `IAudioStreamProvider.OpenAsync`, `StreamSourceNode` (ring, dedicated feeder, underrun, resampling), `IAudioEngine.OpenAsync`/`OpenFromPathAsync`, the MP3 stream path, streamed `Voice.Seek`, `IsBuffering`/`Underruns`, `StreamEnded`/`Faulted`, single-use and `CanSeek` rules, `LeaveOpen`, dispose-closes-the-stream. | a streamed MP3 rendered offline equals the `Load`ed buffer sample-for-sample at the same rate, and a 48 kHz stream in a 44.1 kHz context lands on the same samples as a 48 kHz buffer does; an underrun writes zeros and increments the counter and never blocks; a seek produces the frame after the refill and nothing in between but silence; a non-seekable stream (a synthetic forward-only wrapper) streams and reports `CanSeek == false`; a second `Start` throws; disposing a streamed clip aborts a feeder parked in a stalled read, and with `LeaveOpen` only closing the caller's stream does; an `OpenAsync` cancelled before the first bytes returns cancelled rather than hanging; no test starts a feeder thread | ~1,100 / ~650 |
| 4 | **Tags.** ID3v2 (v2.2/2.3/2.4, all four text encodings, extended header, unsynchronisation, `APIC`, ID3v1 fallback) and WAV `LIST/INFO`, mapped onto `AudioTags`; `AddMp3Audio()` unchanged, the provider fills it. | a tag corpus asserted field by field, including UTF-16 with a BOM and an `APIC` with and without a description; every truncation of every tag buffer at every length is either a valid parse or an `AudioFormatException`, never an index crash; artwork bytes round-trip and decode through `IImageDataFactory` | ~700 / ~600 |
| 5 | **The demo and the documents.** The Audio page gains an MP3, a streamed clip with a scrubber, a cover image and a buffering indicator; `AUDIO.md` per D15; `AUDIO-GRAPH.md`'s node table; `DEVELOPER-GUIDE.md`'s Audio section. | a human hears an MP3, drags a scrubber on a streamed track, sees the title and the cover, and unplugs the network in the middle | ~200 / ~100, plus documentation |
| 6 | **Later formats**, one package each: Ogg (NVorbis), then FLAC. | the same seam tests with a different provider, which is the point: no change to stage 0-3 code | ~250 / ~150 each |

Stages 0 and 1 are the invasive ones, and both are behaviour-preserving apart from D15's rows, which is
why they come first: they change the shape of the package with the format count still at one, so the
first compressed file arrives at a seam that is already tested.

## Risks

Ordered by how likely each is to sink the work rather than by how alarming it sounds.

1. **Seek granularity on compressed input is a promise the API may not be able to keep.** NLayer
   seeks to the MPEG frame preceding the requested position and decodes forward; a frame is 26 ms and
   the bit reservoir spans frames, so the first samples after a seek are decoder-warm rather than
   exactly the reference. A decoded clip is sample-exact, so the API has two answers to "did my seek
   land", and a caller who builds a waveform display on it will find out. The mitigation is
   documentation plus open question 4, not a fix: the only way to be exact is to decode from the
   start, which is the whole file in memory. **This is the risk most likely to force an API
   reconsideration**, which is why it is first.
2. **The ring is realtime code that no test can hear.** A single-producer/single-consumer ring with
   acquire/release ordering is small and subtle, and a wrong memory order is a heisenbug that appears
   as a click on a loaded machine. The mitigation is structural - the ring is a plain class with no
   audio in it and is tested single-threaded across wrap-around, the node never touches the decoder,
   and a test proves no block is reused before it is released - plus the demo page and a manual
   runbook entry. **The part that cannot be retired in CI is the production feeder's timing**, and it
   is exactly what `AUDIO-GRAPH-PLAN.md` risk 1 already says about the sinks.
3. **NLayer is the third thing the deliverable depends on, and the first decoder.** MIT and
   fully-managed, with no reflection - all verified - but it is a single-maintainer package and it
   becomes load-bearing for the feature's most visible claim. AOT is a publish test rather than a
   belief (D12). If it ever became unusable, the fallback is a different managed decoder or nothing:
   a native codec is refused by policy, and writing layer 3 is not a plan. Naming that now is cheaper
   than discovering it in a release branch.
4. **ID3v2 is a parser with a long tail.** Four encodings, three versions, an unsynchronisation mode,
   a footer, and frames that are nested or mis-sized in the wild. It is the least architectural work
   in the plan and the most likely to eat a week. Mitigation: stage 4 is the last implementation stage
   and is independently optional, playback never depends on it, and the truncation test in stage 4 is
   the one that catches the class of bug that matters - a hostile file crashing the load rather than a
   title being missing.
5. **`Duration` becoming nullable is a break in a stacked change.** A reviewer may reasonably refuse
   it, and there is no version of the feature where a streamed clip has a non-null duration it can
   trust. The escape hatch is small and worth having ready: keep `AudioClip.Duration` non-null for
   decoded clips only and give streamed clips through a different accessor, which is uglier but
   source-compatible. Recorded so the argument is had with the options on the table.
6. **Decode cost on a slow machine looks like a bug in the graph.** The feeder is off the render
   thread, so the failure mode is underruns and silence, not a dropout in the DSP - which is the right
   failure but a confusing one. Mitigation: `Underruns` is a number, `IsBuffering` is a boolean, and
   the demo's page shows both, so "it stutters" becomes a count rather than a report.

   **Its cost is one thread per streamed clip**, and that is honest rather than free: an application
   that streams eight tracks at once has eight decode threads, where the graph has one render thread
   per device. A shared feeder scheduler - one thread serving every streamed clip, the way the shared
   audio dispatch thread in `AUDIO-GRAPH-PLAN.md` D4 would serve every context - is the same deferred
   optimisation, and it is deferred for the same reason: it trades isolation (a stuck decode blocks
   every clip) for a thread count that is already small in the case this feature targets. **A player
   plays one track at a time**, so the count that matters is one.
7. **Two tag models mapped into one type is lossy in both directions.** WAV's `INFO` has no picture
   and no track/disc pair in the forms ID3v2 has; ID3v2 has frames WAV cannot express. The mapping is
   a policy - what `AlbumArtist` means for a WAV, whether `TXXX` frames are kept - and a policy that
   is not written down becomes an inconsistency between two providers. Mitigation: the mapping table
   is part of the stage-4 documentation, and `AudioTags` has no member that only one format can fill.
8. **Stream ownership will be got wrong by someone.** `OpenAsync` takes the stream and `Load` does not,
   `LeaveOpen` flips it, and a caller who opens a file per track while skipping quickly will either
   leak handles or dispose one twice. The rule is one paragraph in the documentation and one test per
   path; the exposure is real because the mistake is silent (`FileStream` handles are not scarce until
   they are).

## What this must not preclude

Nothing here is work, and none of it is a decision. It is a short list of things that are cheap today
and structural later.

1. **A second kind of streaming source.** `StreamSourceNode` takes an `IAudioStreamDecoder` and knows
   nothing about files, so a video demuxer's audio track, a capture device or a generated tone plugs in
   unchanged. That is the video plan's reserved seam, and keeping the node's constructor open is the
   whole of the work.
2. **A native decoder behind the seam, if the policy ever changes.** `IAudioFormatProvider` is public
   and the core package names no decoder, so a platform-specific provider can be added without
   touching the factory, the clip or the graph. The policy refuses one today; the shape does not.
3. **Gapless playback**, which needs three things that are cheap now: the encoder delay and padding
   are already in the header the decoder reads, the ring is a policy object rather than a fixed
   constant, and `StreamSourceNode` is a public node that a richer source (two decoders, one ring) can
   sit beside.
4. **Async duration.** `Duration` is a get-only property on an immutable type today; adding a
   `DurationChanged` event or an `EstimateDurationAsync` later is additive, provided nothing in the
   API assumes the value never changes after load - which is why `OpenAsync` never starts a scan
   behind the caller's back in v1.
5. **Offline export of a streamed clip.** `OfflineAudioContext` renders the same node graph with a
   driver that asks for quanta until a length is reached, so a streamed clip is already renderable
   offline; the missing piece is a frame extractor, which is a driver question and not a decoder one.
6. **An HTTP or AssetLoading adapter**, whose shape is sketched above and which needs nothing from
   stages 0-4 beyond `OpenAsync`.
7. **Format routing by path at the edges.** `LoadFromPath`/`OpenFromPathAsync` exist so an asset router
   can pick a loader by extension while the bytes still decide the format, which is the only way the
   two rules - "an extension is a hint" and "a URI has no bytes" - can both hold.
8. **A feeder that can be cancelled.** `ReadAsync(ct)` in the feeder would let the caller's token abort
   a read instead of relying on `Dispose` closing the stream (D7). It is deferred because it puts an
   async state machine in the one path that deliberately blocks, and because the abort that matters -
   a disposed clip - already works.
9. **A format that needs a seekable stream.** A decoder that must look backwards can either ask for the
   copy path or declare the requirement so the factory refuses early; neither is built, and both are
   additive to `IAudioFormatProvider`/`IAudioStreamProvider` rather than changes to them.
