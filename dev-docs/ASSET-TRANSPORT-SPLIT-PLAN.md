# The asset transport split plan

Status: **stages 0, 1 and 2 are built; this document is the record of how they were designed.** Where the
code landed differently from the text below, "As built, and where this plan was wrong" at the end records
it rather than leaving a reader to find the difference. This document proposed splitting
`Kolvir.Feature.AssetLoading` into **transports**, which know where bytes come from, and **decoders**,
which know what those bytes become, so that `Kolvir.Feature.AssetLoading.Http` stops mentioning
`ImageData` and adding `AudioClip` to it touches no file in that package.

It builds on [ASSET-LOADING.md](ASSET-LOADING.md), which is landed: the manager, the priority queue,
the cancellation rules and the `Image` integration all exist and their tests pass. This plan changes
no production code. It changes two documents: [ASSET-LOADING.md](ASSET-LOADING.md), whose sections
2.1 to 2.3, 3.3 and 4.1 (and one paragraph of 3.1) describe the fused design, and the superseded
sketch at the end of [AUDIO-FORMAT-PLAN.md](AUDIO-FORMAT-PLAN.md). A reader who opened only those
would otherwise believe the HTTP factory still knows what an image is.

The register is the one [AUDIO-FORMAT-PLAN.md](AUDIO-FORMAT-PLAN.md) and
[ASSET-LOADING.md](ASSET-LOADING.md) use: a decision is recorded with its reason, an option that was
rejected is recorded with the reason it lost, and where I disagree with a decision already taken it
is recorded as disagreement rather than smoothed into agreement.

Paths are relative to `src/features/` unless they say otherwise.

## What the split is for

The user's requirement, in their words:

> We need to update how Kolvir.Feature.AssetLoading works internally. Currently we're mixing the
> concerns of the loading transport (i.e. HTTP) and the parsing/creation of the object types exposed
> (e.g. 'ImageData'). We need to split those concerns up. It should be possible to separately
> register transports with the asset loading system; and parsing/creation factories. In other words,
> the HTTP transport should have no knowledge of ImageData (or AudioClip, which we'll be adding to
> it).

Three things make that more than tidying:

- **A package is the wrong shape today.** `HttpAssetLoaderFactory : IAssetLoaderFactory<ImageData>`
  and `HttpAssetLoader : IAssetLoader<ImageData>`. `ImageData` is in the type of every member the
  HTTP package exposes except its options, so `AudioClip` cannot be added without editing the HTTP
  package - and the seam cannot be fixed later without breaking whoever took the package.
- **A transport is a reusable thing and a result type is a separate axis.** HTTP, a file, an
  embedded resource, a byte array in memory: each is one answer to "where", applicable to every
  answer to "what". Fusing them means N transports times M result types is N×M hand-written
  factories, and the fused factory can only be written by someone who knows both.
- **The test is structural, not behavioural.** The proof that the seam is real is that adding audio
  touched no file in `Kolvir.Feature.AssetLoading.Http`. A behavioural test can be satisfied by a
  `switch` on the result type; a package that cannot name the type cannot contain one.

Three decisions about *how* to split have already been taken and are treated as settled below:

1. **A transport hands a decoder a stream, not bytes, and each handle gets its own stream.** No
   shared-buffer model at the transport level.
2. **The scope is the seam, `AudioClip` asset loading, and a structural test** that
   `Kolvir.Feature.AssetLoading.Http` references neither imaging nor audio.
3. **The existing public API may be reshaped freely.** `IAssetLoaderFactory`,
   `IAssetLoaderFactory<TResult>` and `IAssetLoaderProvider`'s shape are not preserved for their own
   sake.

Decision 1 has a price, and D7 is where it is written down rather than absorbed.

## Where the code stands today

Verified by reading the tree at `dcb5ea21`, because several decisions turn on what is actually there
rather than on what the document says.

- **`IAssetLoader` is a per-consumer handle**: `Priority`, `CanLoadNow`, two handler pairs with
  disposable tokens, and a single-use `Task<object?> LoadAsync(ct)`. `IAssetLoader<TResult>`
  redeclares the task. This type is right and the split does not change it.
- **`IAssetLoaderFactory.TryCreateAssetLoader(Type resultType, string uri, out IAssetLoader?)`** asks
  a factory to serve a URI *as a type*. `IAssetLoaderFactory<TResult>` supplies the untyped member
  through a default interface member that compares `typeof(TResult)` exactly.
- **`AssetLoaderProvider`** walks the factories in registration order, applies no rule beyond the
  order, and throws when a factory's two members disagree about the type.
- **`HttpAssetLoaderFactory : IAssetLoaderFactory<ImageData>`** takes an `IImageDataFactory` and owns
  everything type-agnostic: it claims `http`/`https`, keeps one `HttpAssetFetch` per canonical URI
  with handles attaching to it, counts capacity in **fetches** (total and per host), keeps a weak
  waiter list, wakes the right subset on a freed slot, arms one timeout per fetch, and reads the
  whole body into a `byte[]`.
- **`HttpAssetLoader : IAssetLoader<ImageData>`** carries the consumer's priority and token, asks its
  factory `CanLoadNow`, and decodes that handle's own `ImageData` from the shared bytes on the
  ambient (UI) context.
- **`HttpAssetFetch`** holds the bytes, the handle count, the abort token and the timeout flag, and
  aborts the request when the last handle leaves.
- **`AddHttpAssetLoading()`** registers the options, the factory and (through `AddAssetLoading()`)
  the manager. It can only be called by an application that resolved `IImageDataFactory`.
- **`ImageSourceLoadingState`** (the control integration) resolves `IAssetLoaderProvider` and
  `IAssetLoadManager` from `Control.Services` and calls
  `provider.TryCreateAssetLoader<ImageData>(uri, out loader)` then `manager.LoadAsync(loader, ...)`.
  It changes nothing under the split if the provider keeps that member, which D6 decides it does.
- **`ImageDataFactory.LoadFromStream`** already takes a `Stream` and buffers a non-seekable one up to
  64 MiB. **`AudioClipFactory.OpenAsync(Stream, options, ct)`** already takes a `Stream`, and
  `AudioClip` already knows whether it is streamed and whether it owns the stream (`LeaveOpen`).
  Neither decoder needs a new decode API.
- **`.Http`'s `.csproj`** references `..\..\core\Kolvir\Kolvir.csproj` and
  `..\Kolvir.Feature.AssetLoading\Kolvir.Feature.AssetLoading.csproj`, and its `<Description>` says
  the package "produces the decoded image the library's Image control draws".

The HTTP package's use of core is exactly three things: `ImageData`, `IImageDataFactory`, and
`HandlerToken<Action<object>>`.

## The shape of the seam

```csharp
public interface IAssetTransport
{
    bool TryCreateFetch(string uri, [NotNullWhen(true)] out IAssetFetch? fetch);
}

public interface IAssetFetch
{
    bool CanLoadNow { get; }
    IDisposable AddCanLoadNowChangedHandler(Action<object> handler);
    void RemoveCanLoadNowChangedHandler(Action<object> handler);
    Task<AssetContent> FetchAsync(CancellationToken cancellationToken);
}

public sealed class AssetContent : IDisposable
{
    public AssetContent(Stream stream);

    public bool IsDetached { get; }
    public Stream Stream { get; }                 // throws after a detach
    public bool TryDetach(out Stream stream);     // one-way; false on a second call
    public void Dispose();                        // closes the stream unless detached
}

public interface IAssetDecoder
{
    Type ResultType { get; }
}

public interface IAssetDecoder<TResult> : IAssetDecoder
{
    Type IAssetDecoder.ResultType => typeof(TResult);

    Task<TResult> DecodeAsync(AssetContent content, CancellationToken cancellationToken);
}
```

and the composed handle, internal to the base package:

```csharp
internal sealed class AssetLoader<TResult> : IAssetLoader<TResult>
{
    private readonly IAssetFetch _fetch;
    private readonly IAssetDecoder<TResult> _decoder;
    // Priority, its handler pair, and the availability handler pair forwarded to _fetch.

    public async Task<TResult> LoadAsync(CancellationToken cancellationToken)
    {
        using AssetContent content = await _fetch.FetchAsync(cancellationToken);

        return await _decoder.DecodeAsync(content, cancellationToken);
    }
}
```

The `using` is the whole ownership story in five lines: **the loader owns the content for the length
of the decode, and a decoder that needs the stream after that must detach it.** D3 and D4 are the
rules behind that.

## Decisions

### D1. A transport answers where, a decoder answers what, and the provider multiplies

`IAssetTransport` is a singleton per application that claims URIs and vends a per-request
`IAssetFetch`. `IAssetDecoder<TResult>` is a singleton per result type and turns one content into one
`TResult`. Neither names the other, and neither is generic over a result type.

The jobs the fused factory did split cleanly, and that is the whole of the seam:

| Today (`IAssetLoaderFactory`) | After the split |
| --- | --- |
| claims a URI | `IAssetTransport.TryCreateFetch` |
| checks `resultType == typeof(TResult)` | the provider looks up `IAssetDecoder` by `ResultType` |
| creates an `IAssetLoader<TResult>` | the provider creates `AssetLoader<TResult>` over a fetch and a decoder |
| decode inside the loader | `IAssetDecoder<TResult>.DecodeAsync` |

**The simplification is a cross product, and it should be said out loud rather than left to be
noticed.** Registrations go from N×M hand-written factories to N transports plus M decoders, and the
provider computes the product at run time. That also deletes the provider's loud
disagreement check (today's `InvalidOperationException` when a factory claims a type and hands back a
loader for another one): there is no longer a second answer to disagree with, because the decoder *is*
the answer to "what". The `IAssetLoaderFactory<TResult>` default interface member, the exact-type
comparison in it, and the argument in §2.1 about override/redeclare all go with it.

**The capability that is lost is real and should be recorded.** Today a factory may refuse a URI *for
one result type* and accept it for another - §2.1's own example is configuration over `https` refused
while the same configuration from a local path is fine. After the split a transport sees only the URI
and a decoder only the content, so "this URI may be fetched but not decoded as an audio clip" is not
expressible without putting the result type back into the transport's signature. I expect that to
cost nothing in practice - the reason to refuse is almost always the format, and a decoder that cannot
read the bytes throws `ImageFormatException`/`AudioFormatException`, which is what those exceptions
exist for - but it is a capability removed, not a complication avoided, and open question 2 keeps the
door open.

### D2. One member on the transport, not a claim and a fetch

The obvious shape is `bool Claims(string uri)` plus `Task<AssetContent> FetchAsync(string uri, ct)`,
and it is what the brief sketches. I am not proposing it: it is two members that must agree about the
same URI, which is exactly the hazard `IAssetLoaderFactory<TResult>` had to document
(`ASSET-LOADING.md` §2.1 - "a disagreement between the two is invisible") and exactly the check the
loud throw in `AssetLoaderProvider` exists to catch. A single `TryCreateFetch` makes the claim and the
fetch the same decision, allocates nothing on a refusal, and parses a URI once.

The three gate members are on `IAssetFetch` rather than on `IAssetTransport` because a notification
has to say *which* waiter may start, and the waiter is per request. The transport still owns the
counts and the per-host policy; it hands each request a small object that answers for it, exactly as
`HttpAssetLoaderFactory` hands each caller an `HttpAssetLoader` today.

This is a departure from the brief's "a URI claim and a fetch", and it is the smallest one in the
plan: if a reviewer wants a separate `Claims`, the cost is one more member on the interface and one
more place for the two answers to drift.

### D3. The content owns the stream, and the timeout stops at the handover

`AssetContent` is the transport's hand-out. It owns the stream until either it is disposed or the
stream is detached from it, and disposal closes the stream **exactly once, only if it is still
owned**. Three rules make that unambiguous:

- **`Stream` throws after a detach.** A decoder that detached and then keeps the property is a
  programming error that reports itself at the first use, not an `ObjectDisposedException` from a
  network stream a layer down.
- **`TryDetach` is one-way and returns false the second time.** There is no detach-back: a decoder
  that decides it does not want the stream after detaching owns closing it.
- **Disposing a detached content does nothing to the stream.** This is what makes the loader's
  `using` safe on every path: after a detach it is a no-op, before it is the close.

**The timeout moves with the stream, and it is the subtlest piece of the split.** Today
`HttpAssetLoaderFactory` arms `CancelAfter(timeout)` on the fetch's abort token and reads the whole
body before completing, so one deadline covers headers and body. A stream-returning transport has the
body read *after* `FetchAsync` returns, by a decoder, possibly on another thread. If the deadline
stayed on the token that was handed to `SendAsync`, it would cover only the headers and a stalled body
would hang the decoder forever; if it stayed armed for a streamed clip's whole life it would cancel a
song halfway through. So:

- the transport arms the deadline per content, wrapping the response stream in a private
  `TimeoutStream` that owns the timer;
- the deadline covers the bytes the **framework** reads - headers plus whatever the first decoder
  takes before handing over;
- detaching disarms the timer and transfers the wrapper, so a streamed consumer reads at its own pace
  with no deadline;
- disposing the content cancels the timer and closes the stream.

That keeps `HttpAssetTransportOptions.Timeout` meaning what it means today (a total deadline for a
fetch the feature drives) rather than silently becoming an inactivity timeout. Whether it *should*
become one once streaming is real is open question 5.

`AssetContent` is `IDisposable`, not `IAsyncDisposable`. The HTTP response disposes synchronously and
a file handle does too; a transport that needed an async close would be an additive change, and it is
listed under "what this must not preclude" rather than guessed at now.

### D4. A decoder takes the stream only by detaching, and detaching is a closing obligation

The rule, in the order it applies:

1. **A decoder that consumes the stream before returning does not detach.** The loader's `using`
   disposes the content, which closes the stream. The image decoder is this case: it reads the stream
   to the end inside `DecodeAsync`.
2. **A decoder that needs the stream after returning detaches**, and takes on closing it - directly,
   or by handing it to a result that closes it. The streamed audio decoder is this case, and the
   `AudioClip` closes it when the clip is disposed.
3. **A decoder that detaches and then fails closes the stream itself.** `TryDetach` is a transfer, so
   the content will not clean up after it. Every detach site needs the matching `catch`.
4. **If a decoder does not detach and retains the stream, it gets a closed stream.** The loader
   disposes the content as soon as `DecodeAsync` returns; a retained reference fails at the next read
   rather than leaking a socket. Loud and deterministic, which is the right failure for a decoder
   bug.

There is no flag a decoder can set to say "keep this open for me" other than detaching, and no
callback from the content to the decoder. One owner at a time, and the transfer is explicit.

### D5. A decoder is registered per result type, exactly one per type, and a duplicate is an error

```csharp
services.AddAssetDecoder(new ImageAssetDecoder(images));   // IAssetDecoder<ImageData>
services.AddAssetDecoder(new AudioAssetDecoder(audio));    // IAssetDecoder<AudioClip>
```

- **The key is `Type`, compared exactly** - the same rule, for the same reason, as the old factory's
  default member: an assignability test would let a decoder for `object` claim every request, and
  deciding it needs reflection over the type, which `FEATURE-COST-POLICY.md` §3 keeps alive. Lookup is
  a dictionary pass over the registered list, built once when the provider is constructed.
- **Two decoders for one type throw at startup**, naming both implementation types. There is no
  ordering that means anything for "which of these two turns bytes into an `ImageData`", so silently
  picking the first would be the failure mode the provider currently throws on. `TryAddEnumerable`
  still makes registering the same instance twice harmless.
- **The member set is deliberately thinner than the factory's.** `IAssetDecoder<TResult>` adds one
  method and supplies `ResultType`; there is no non-generic `DecodeAsync`, because the only caller is
  the generic composed handle and a non-generic path would need the boxing wrapper §3.14 describes.
  A decoder writes one method with no cast in it.
- **A decoder cannot decline after seeing the bytes.** Declining would mean the stream had been read,
  and there is no way to give it back to another decoder. The type is the whole routing key; a decoder
  that cannot read the bytes throws the format exception, which the control integration already
  reports as `SourceLoadError` (`ASSET-LOADING.md` §6). Open question 1 keeps a cheap `CanDecode`
  visible in case format routing is ever wanted.

### D6. The composition lives in `AssetLoaderProvider`, and the loader surface does not move

`AssetLoaderProvider` becomes the composer: it holds the transports in registration order and the
decoders by exact type, and `TryCreateAssetLoader<TResult>(uri, out loader)` is the cross product
D1 describes.

```csharp
public interface IAssetLoaderProvider
{
    bool TryCreateAssetLoader<TResult>(string uri, [NotNullWhen(true)] out IAssetLoader<TResult>? loader);
}
```

That member is **unchanged**, and that is a decision rather than laziness. `ImageSourceLoadingState`
already calls exactly it, and the control integration is the one thing this work must not break; a
provider that still answers it means the `Image` surface, its state machine and its whole test suite
change by zero lines. The manager, `IAssetLoader`, `IAssetLoader<TResult>` and `IAssetLoadManager`
change by zero lines too, which is what makes D13 possible.

The composed handle is `AssetLoader<TResult>`, internal to the base package:

- `Priority` and its handler pair are its own - they are per consumer, and the transport has no
  business preferring one consumer over another.
- `CanLoadNow` and its handler pair are forwarded to the `IAssetFetch`. **The handle re-raises rather
  than passing the fetch's handler through**, so the documented sender stays the loader
  (`ASSET-LOADING.md` §3.13 and `IAssetLoader`'s own contract). The manager ignores that sender
  (`AssetLoadManager.OnCanLoadNowChanged` says so), so both shapes work; preserving the contract is
  cheaper than amending it.
- The fetch and the handle have the same lifetime: one is created with the other and neither is
  reachable without the other, so the handle-to-fetch subscription is a cycle with no root, not a leak.

Why not have the transport return an `IAssetLoader` directly? Because the result type is the
decoder's, and the transport is the thing that must not know it. The two small types are the price of
D1, and they are different layers: `IAssetFetch` is the transport's per-request state,
`IAssetLoader` is the manager's handle. Their three shared member names look like duplication and are
not.

### D7. N handles on one URI become N requests - what decision 1 costs, stated plainly

Today, one URI in flight is fetched once and every handle attaches; the fetch is refcounted and
aborted when the last handle leaves. Streams cannot be shared: a stream has a position, a decoder
reads to the end, and two decoders over one stream would interleave. So with decision 1:

```
  control A ---- handle A (priority Visible,  token A) ---> fetch A ---> stream A ---> decode A
  control B ---- handle B (priority Background, token B) ---> fetch B ---> stream B ---> decode B
```

**One URI asked for N times is N requests, N bodies and N decodes.** That is right for audio and
wrong for a screen showing one icon forty times:

- forty `Image` controls following `https://example.test/logo.png` produce forty GETs. The server may
  answer thirty-nine with a 304 or from its cache, but they are still forty round trips, and
  `HttpClient`'s default handler has no response cache, so with no cache headers it is forty full
  bodies.
- with a per-host limit of three, the duplicate work now *queues*: thirty-seven requests sit ahead of
  a genuinely new image at equal priority, because equal priorities are FIFO (§3.6), and the queue's
  advertised job is to put what is on screen first. The icon appears after the first of its
  duplicates; the rest are waste that delays something else.

I do not think that is acceptable as a resting state, and I am recording it as a deliberate cost
rather than burying it: the split buys a clean seam by giving up in-flight sharing, and the seam is
worth it. What must not happen is the cost being rediscovered as a bug.

Three things are recorded so the cost is bounded rather than open-ended:

- **The seam for a bounded cache is the transport, as a decorator.** A type implementing
  `IAssetTransport` that keeps a small LRU of bodies, tries its store before delegating, and returns
  a fresh `MemoryStream` over the bytes for each fetch. It sits *outside* the transport that returns
  streams, so decision 1's "no shared-buffer model at the transport level" is intact: the transport
  package has no buffer model, and an application that wants one wraps it. The URI is the cache key
  and the transport is the only layer that knows it, which is why the seam is there and not at the
  decoder.
- **A cache is not in this work.** It is open question 3, with the measurement that would settle it
  (the demo page, forty rows of one tile, counting requests).
- **The transport keeps no completed state.** With sharing gone there is no in-flight map at all, so
  the existing "a completed fetch leaves no bytes behind" test becomes "the transport holds no
  request after it ends", which is a stronger and simpler guarantee.

Two things get *better* and belong in the same paragraph, because a cost written without them is
propaganda:

- The handle/shared-fetch split existed to stop two controls fighting over one `Priority` and one
  cancellation (§4.1). With no shared fetch, that hazard is gone at the root: one control being
  disposed can no longer cancel another's request, because there is no other's request.
- The old objection that a limit counted handles while the real limit was on fetches (§3.1)
  disappears: one request per handle (D8).

### D8. Capacity counts requests, which are now handles, and a slot is released at the handover

`HttpAssetTransport` keeps the total and per-host counters and the waiter list, and drops the
in-flight map. `CanLoadNow` is `total < max && hostCount(host) < maxPerHost`, evaluated now, reserving
nothing - §4.2 survives verbatim.

**Where a slot is released changes with the stream, and it is a decision.** Today it is released when
the body has been read. A stream-returning transport cannot say that: the body is read by a decoder,
and for a streamed audio clip the read lasts as long as the clip plays. So:

- **A slot is released when the content stops being the transport's**: on disposal, or on detach.
- For an image the difference from today is bounded by the decode (a few milliseconds).
- For a streamed clip the slot is released at the detach - right after `OpenAsync` has read its
  prefix - so a song does not hold a slot for its duration. **The consequence is that a detached
  stream is no longer counted**, so N streamed clips from one host can exceed the per-host limit. That
  is accepted: the alternative is a slot held for a whole track, which would stall every image on that
  host behind a song the queue cannot preempt (§3.5). Open question 4 records a connection budget that
  survives detach, if a real application ever needs one.
- The count still moves synchronously, inside `FetchAsync`, before its task exists, so a walk that
  starts one request and re-reads every gate sees the slot taken (§4.2's overshoot rule is intact).

### D9. Image loading: the decoder does not detach, and the buffering stays where it is

```csharp
internal sealed class ImageAssetDecoder(IImageDataFactory images) : IAssetDecoder<ImageData>
{
    public Task<ImageData> DecodeAsync(AssetContent content, CancellationToken cancellationToken) =>
        Task.FromResult(images.LoadFromStream(content.Stream));
}
```

- **It does not detach.** `ImageData` owns decoded pixels, not the stream (`ImageDataFactory`'s own
  remark: "a load produces self-contained data"), so the loader's `using` closes the response right
  after the decode.
- **It does not buffer.** `LoadFromStream` already buffers a non-seekable stream, bounded by
  `BufferLimit`, because a provider has to look at the start twice. An HTTP response is exactly that
  case, and putting a second copy in the decoder would double it. Today the transport reads the whole
  body into a `byte[]` and hands it to `LoadFromBytes`, which copies it into a `MemoryStream`; after
  the split there is one buffer instead of two.
- **The decode stays on the UI thread.** `LoadAsync`'s await resumes on the ambient context (§3.12),
  exactly as it does today inside `HttpAssetLoaderFactory.DecodeAsync`, and an animated `ImageData`
  needs that context. The decoder adds no `ConfigureAwait(false)`, and a synchronous throw from
  `LoadFromStream` is fine: `LoadAsync` is `async`, so it becomes the task's exception rather than an
  exception from the call that submitted the handle.
- **A truncated body now fails in the decoder**, as an `ImageFormatException` from the read rather
  than an `HttpRequestException` from a completed body read. The control integration reports whatever
  it gets through `SourceLoadError`, so the surface is unchanged; the exception type is not, and that
  belongs in the release notes for stage 0.

### D10. Audio loading: the decoder detaches only when the clip is streamed, and never sets `LeaveOpen`

```csharp
internal sealed class AudioAssetDecoder(AudioClipFactory audio) : IAssetDecoder<AudioClip>
{
    public async Task<AudioClip> DecodeAsync(AssetContent content, CancellationToken cancellationToken)
    {
        AudioClip clip = await audio.OpenAsync(
            content.Stream,
            new AudioLoadOptions { LeaveOpen = false },
            cancellationToken);

        if (!clip.IsStreamed)
        {
            return clip;   // buffered: the loader disposes the content, which closes the stream
        }

        if (!content.TryDetach(out _))
        {
            // Nothing else detaches this content, so this is a bug in this class rather than a state.
            clip.Dispose();
            throw new InvalidOperationException("The content was already detached.");
        }

        return clip;       // the clip owns the stream and closes it on Dispose
    }
}
```

- **Detach iff `IsStreamed`.** `OpenAsync` returns a buffered clip for a format that cannot stream,
  having read the stream to the end; detaching there would leak the stream, because a buffered clip
  owns nothing. `IsStreamed` is the factory's own answer to which happened (§D7 of the audio plan), so
  the decoder asks rather than guesses.
- **`LeaveOpen` is always false on the asset path, and it is not surfaced to applications.**
  `LeaveOpen` exists so a caller that supplied a stream can keep it after the clip (`AUDIO.md`); an
  asset-loaded clip's stream was created by the framework from a response the application never saw.
  `LeaveOpen = true` there would keep the response and the connection open with no reference an
  application could close, which is a leak with a friendly name. The decoder sets `false`; the clip
  disposes the stream, which disposes the response. This is a departure from the brief's "LeaveOpen
  governs closing it": the mechanism still governs, and the asset path always sets it false.
- **A streaming failure closes what was opened.** If `OpenAsync` throws, the content still owns the
  stream and the loader disposes it; if it returns a clip and the detach somehow fails (it cannot -
  the content was not detached), the clip owns nothing and the loader closes the response.

### D11. Packages, files, registrations - and what `.Http` stops being

Four packages, two of them new. The rule that shapes the layout is that a package may name a thing
only if it also *is* that thing.

| Package | References | Ships |
| --- | --- | --- |
| `Kolvir.Feature.AssetLoading` (base) | core `Kolvir` | the seam, the manager, the provider, `AddAssetLoading`/`AddAssetTransport`/`AddAssetDecoder`, and the `Image` control integration |
| `Kolvir.Feature.AssetLoading.Http` | base only | `HttpAssetTransport`, `HttpAssetTransportOptions`, `AddHttpAssetTransport()` |
| `Kolvir.Feature.AssetLoading.Imaging` (new) | core, base, `.Http` | `ImageAssetDecoder`, `AddImageAssetDecoding()`, `AddHttpAssetLoading()` |
| `Kolvir.Feature.AssetLoading.Audio` (new) | base, `.Http`, `Kolvir.Feature.Audio` | `AudioAssetDecoder`, `AddAudioAssetDecoding()`, `AddHttpAudioLoading()` |

The base package keeps the `Image` integration - and therefore keeps referencing core - because
moving it would change the `using Kolvir.Feature.AssetLoading;` line in every application that already
uses `SourceUri`. It ships no decoder and no transport.

**File by file:**

| File | Change |
| --- | --- |
| `AssetLoading/common/IAssetTransport.cs` | new |
| `AssetLoading/common/IAssetFetch.cs` | new |
| `AssetLoading/common/AssetContent.cs` | new |
| `AssetLoading/common/IAssetDecoder.cs`, `IAssetDecoder.OfT.cs` | new |
| `AssetLoading/common/AssetLoader.cs` | new - the composed `AssetLoader<TResult>` |
| `AssetLoading/common/IAssetLoaderFactory.cs`, `IAssetLoaderFactory.OfT.cs` | deleted |
| `AssetLoading/common/AssetLoaderProvider.cs` | rewritten: two lists, exact-type decoder lookup, duplicate check, first claiming transport wins |
| `AssetLoading/common/AssetLoadingServiceCollectionExtensions.cs` | `AddAssetLoaderFactory` replaced by `AddAssetTransport` and `AddAssetDecoder` |
| `AssetLoading/common/ImageSourceLoadingState.cs` | unchanged (D6) |
| `AssetLoading.Http/common/HttpAssetLoaderFactory.cs` | becomes `HttpAssetTransport.cs`; loses `IImageDataFactory`, the in-flight map and the byte reading |
| `AssetLoading.Http/common/HttpAssetFetch.cs` | deleted - there is no shared fetch |
| `AssetLoading.Http/common/HttpAssetLoader.cs` | becomes `HttpAssetFetchHandle.cs`, implementing `IAssetFetch` |
| `AssetLoading.Http/common/HttpFetchResult.cs` | deleted - one observer means the fetch throws instead of returning a value |
| `AssetLoading.Http/common/HttpAssetLoaderOptions.cs` | becomes `HttpAssetTransportOptions.cs` |
| `AssetLoading.Http/common/HttpAssetLoadingServiceCollectionExtensions.cs` | becomes `HttpAssetTransportServiceCollectionExtensions.cs`, `AddHttpAssetTransport()` |
| `AssetLoading.Http/Kolvir.Feature.AssetLoading.Http.csproj` | see below |
| `src/demo/Kolvir.Demo.App/DemoAssetLoaderFactory.cs` | becomes `DemoAssetTransport.cs`: it claims `demo://`, counts its own fetches per host, keeps its gate and its artificial delay, and returns a stream over the tile it drew instead of a decoded `ImageData` |
| `src/demo/Kolvir.Demo.App/Pages/AssetLoadingPage.cs` | resolves the demo transport instead of the demo factory for its readout; the URIs, priorities and states do not change |
| `src/demo/Kolvir.Demo.App/DemoUi.cs`, `Program.cs` | `AddAssetLoaderFactory(...)` becomes `AddAssetTransport(...)` (four call sites) |
| `tests/features/Kolvir.Feature.AssetLoading.Tests/TestSupport/*` | `ImageLoaderFactory`/`RefusingImageLoaderFactory` become a fake transport; `StubAssetLoaderFactory` becomes a stub transport plus a stub decoder; `MismatchedFactory` is deleted with the provider check it tested |
| `Kolvir.slnx` | the two new projects and their two test projects |

**What the `.Http` `.csproj` drops:**

- `..\..\core\Kolvir\Kolvir.csproj`, the whole reference. It was there for `ImageData`,
  `IImageDataFactory` and `HandlerToken<Action<object>>`; the first two go with the decoder, and the
  third is replaced by a private token class inside the package, because a handler-pair token is not
  widget-facing API and `IDisposable` is the whole contract.
- its `<Description>`, which today says the package "produces the decoded image the library's Image
  control draws", becomes "fetches http and https URIs and hands the response body to a decoder".

The `InternalsVisibleTo` to `Kolvir.Feature.AssetLoading.Http.Tests` stays; the tests still need the
active-request count.

**The demo is a real consumer and moves with stage 0.** `DemoAssetLoaderFactory` implements
`IAssetLoaderFactory<ImageData>` today and the interface is deleted, so the page's own transport is part
of the seam change rather than an afterthought. It becomes a `demo://` transport that draws the tile and
returns a stream over it, which is a smaller class than the factory was: no decode, no `ImageData`. Its
gate - three fetches per host, 220 ms of artificial delay, a notification from the thread that finished
a request - is what makes the queue watchable, and all of it survives the move.

**Registrations, and how they compose:**

```csharp
// HTTP images: one call, no transport named.
services.AddHttpAssetLoading();               // .Imaging: AddHttpAssetTransport() + AddImageAssetDecoding()

// HTTP audio: one call, no transport named.
services.AddHttpAudioLoading();               // .Audio: AddHttpAssetTransport() + AddAudioAssetDecoding()

// Both, without a duplicate transport - every registration is a TryAdd.
services.AddHttpAssetLoading().AddHttpAudioLoading();

// A different transport, with our decoder.
services.AddAssetTransport(new EmbeddedResourceTransport())
        .AddImageAssetDecoding();             // .Imaging, without the HTTP half

// A different result type, with no package at all: a decoder is five lines.
services.AddAssetTransport(new EmbeddedResourceTransport())
        .AddAssetDecoder(new MyConfigDecoder(serializer));
```

`AddHttpAssetLoading()` moves out of `.Http` and into `.Imaging`, and `AddHttpAudioLoading()` into
`.Audio`, because a method that names an image decoder *and* a transport cannot live in the package
that must not name imaging. The trade is stated in the rejected table: an application that uses a
non-HTTP transport with our image decoder takes `.Http` in its build graph (not its deliverable,
`ASSET-LOADING.md` §7's argument), or writes the five-line decoder itself. A fourth package containing
`AddHttpAssetLoading()` and nothing else was rejected as package sprawl for one method.

### D12. The structural test, and what "no reference to imaging or audio" means mechanically

Three checks, in `tests/features/Kolvir.Feature.AssetLoading.Http.Tests/TransportIsTypeAgnosticTests.cs`:

1. **The assembly reference set.** `typeof(HttpAssetTransport).Assembly.GetReferencedAssemblies()` is
   exactly `Kolvir.Feature.AssetLoading` plus `System.*` and `Microsoft.Extensions.*`. Neither
   `Kolvir` nor `Kolvir.Feature.Audio` may appear. This is the mechanical one: with the core project
   reference dropped, a file in `.Http` that names `ImageData` does not compile, so the runtime check
   is a lock on the `.csproj` and not on the code. It fails if someone re-adds the reference, which is
   the regression it exists for - verified once by re-adding it and watching the test fail, then
   removing it.
2. **The declared type names.** No type in the assembly is declared in `Kolvir`'s imaging namespaces,
   and no public member's name or signature mentions `ImageData`, `Image`, `IImageDataFactory`,
   `AudioClip` or `AudioClipFactory`. A name-only check is cheap and catches a re-introduced
   pass-through that would otherwise compile only because core came back with it.
3. **The behavioural proof.** An `IAssetLoader<string>` over HTTP: a test-local `IAssetDecoder<string>`
   that returns the body's text, an `HttpAssetTransport`, and the real manager. If a transport can
   produce a result type it has never heard of, the seam is real; the reference check is the
   *regression* guard for that fact, not the proof of it.

The audio stage's guard is not a test but a command, recorded in the stage's pull request:
`git diff --stat` over `src/features/Kolvir.Feature.AssetLoading.Http/` is empty across the audio
commits. That is the sentence the split exists to make true.

One honest limit: the assembly-reference check is reflection, so it is a test-assembly concern and
never runs in a trimmed application. That is fine - it is a build-time property under test, not
runtime behaviour.

### D13. What survives untouched, and must keep its tests

The manager is not touched, so everything in `ASSET-LOADING.md` §3 and §5 that is not about sharing
survives with its assertion unchanged. Written down so a reviewer can check the claim rather than trust
it; the column is the test file, and every one of them needs no edit except where the note says so.

| Invariant | Where it is argued | Test that must pass untouched |
| --- | --- | --- |
| capacity lives in the transport, never the manager | §3.1 | `AssetLoadAvailabilityTests` |
| `CanLoadNow` is a veto, not a reservation | §3.2, §4.2 | `AssetLoadAvailabilityTests` |
| priority applies only while queued | §3.5 | `AssetLoadOrderingTests` |
| FIFO within a priority, sequence as tie-break | §3.6 | `AssetLoadOrderingTests` |
| the manager never polls | §3.7 | (no test; the code shows it) |
| the walk is re-entrancy safe | §3.8 | `AssetLoadReentrancyTests` |
| cancellation is the manager's guarantee | §3.9 | `AssetLoadCancellationTests`, `AssetLoadCancellationOrderingTests` |
| every handler subscription is released | §3.10 | `AssetLoadLifetimeTests` |
| one outstanding request per handle | §3.11 | `AssetLoadReentrancyTests` |
| decode and every queue change on the UI thread | §3.12 | `AssetLoadThreadTests` |
| handler pairs and disposable tokens | §3.13 | `AssetLoadLifetimeTests` |
| only the generic form is offered to callers | §3.14 | compile-time |
| the started callback, and its ordering | §2.4 | `AssetLoadReentrancyTests`, `ImageSourceLoadingTests` |
| the diagnostics snapshot | §2.6 | `AssetLoadOrderingTests` |
| a late result is disposed, a delivered one is not | §3.9 | `AssetLoadResultDisposalTests` |
| `SourceUri`, the placeholder, the state machine | §6 | `ImageSourceLoadingTests` |

Two tests change meaning rather than shape, and both are listed in the staging table: the sharing
test becomes a request-count test (D7), and the "leaves no bytes" test becomes a content-disposal
test (D8). A third - `StubAssetLoaderFactory.MismatchedFactory`, which proved the provider's
disagreement throw - has no heir, because D1 removes the second answer it disagreed with; deleting it
is part of the argument, not lost coverage.

### D14. What happens to `ImageSourceLoadingExtensions`

Nothing. It resolves `IAssetLoaderProvider` and `IAssetLoadManager` from `Control.Services`, calls
`TryCreateAssetLoader<ImageData>` and `LoadAsync`, and both members survive verbatim (D6). It does
not know a transport exists today and will not know one after, because the provider is the layer that
multiplies transports by decoders.

What does change around it is the registration an application writes - `AddHttpAssetLoading()` now
lives in `.Imaging` - and one behaviour it inherits: a screen showing the same URI many times makes
many requests (D7). `ImageSourceLoadingTests` must therefore pass with no edit, and the demo page's
readout will show the difference in fetch counts rather than in states.

## Rejected, in one table

| Alternative | Why it lost |
| --- | --- |
| Keep `IAssetLoaderFactory` and add a second, audio-shaped factory | That is the fused design with a wider factory; `HttpAssetLoaderFactory` keeps `ImageData` in its signature and adding `AudioClip` still edits the HTTP package, which is the whole problem. |
| A transport that answers "as this result type" | The pair is the fused question, and two answers that must agree are the hazard §2.1 documents. Where and what are separate axes (D1). |
| One shared buffer under N decoders | A stream has a position; two decoders over one stream interleave. A shared buffer is a cache, and a cache is a decorator (D7). |
| Bulk bytes on the content (`ReadAsByteArrayAsync`) instead of a stream | It forces every decoder through a copy, makes a streamed audio result impossible, and is the transport choosing the decoder's access pattern. |
| A transport with `Claims` plus a separate `FetchAsync` | Two members that must agree about one URI (D2). |
| A decoder chosen by reflection from `typeof(TResult)` | Reflection over types is what `FEATURE-COST-POLICY.md` §3 keeps alive; an exact `Type` key in a list is the factory's own established answer (D5). |
| `IAssetDecoder<TResult>.DecodeAsync` plus a non-generic `DecodeAsync` returning `object?` | No non-generic caller exists; it would be the boxing wrapper §3.14 describes for nothing. |
| Two decoders for one type, first or last wins | There is no ordering that means anything for "which of these makes an `ImageData`", and a silent winner is exactly what the provider's disagreement throw exists to prevent (D5). |
| Surfacing `LeaveOpen` on the asset path | The application never supplied the stream; `true` would leak a response and a connection with no reference to close it (D10). |
| `AddHttpAssetLoading()` staying in `.Http` | It would have to call `AddImageAssetDecoding()`, which is `.Http` naming imaging in its source - the coupling the requirement removes (D11). |
| A fourth package holding only the conveniences | Package sprawl for three lines; the decoder packages are already the place an application looks for a decoder (D11). |
| An in-flight map with no sharing, kept "for the future" | Dead state that every test would then have to prove is unreachable; the cache seam is a decorator (D7, D8). |
| Holding a request slot until a streamed clip is disposed | A whole song would hold a per-host slot, and the queue cannot preempt it (§3.5), so every image on that host waits behind it (D8). |
| `IAsyncDisposable` content | No transport needs it today; additive when one does. |
| Keeping the core reference in `.Http` and testing only type names | The compiler stops being the guard, and a re-added `using Kolvir;` would pass the structural check while the coupling returned (D12). |
| A port of `HandlerToken` into the asset package as public API | `.Http` needs three lines of token, not a public type; `IDisposable` is the contract (D11). |

## Non-goals

- **A cache.** The seam is named (D7); the cache is not this work.
- **New transports.** No file, embedded-resource, memory or `data:` transport; HTTP stays the only one.
- **Changes to the manager, the queue, the snapshot or the `Image` surface.** D13 is the list.
- **Changes to `AudioClip`, `AudioClipFactory` or audio decoding.** The decoder calls what exists.
- **An `OpenAsync(string url)` on the audio package.** `AUDIO-FORMAT-PLAN.md` refused it and this does
  not reopen it; the transport is where a URL belongs.
- **Async disposal on `AssetContent`.**
- **Per-decoder priorities, format-based routing, or a decoder that inspects bytes to decline.**
- **Retrying a failed fetch.** `ASSET-LOADING.md` §9.2 leaves retry to the application.

## Open

1. **Should `IAssetDecoder` grow a cheap `bool CanDecode(AssetContent)`?** It cannot decline after the
   stream is read, so a decline would only be useful for a decoder that wants to route on something
   the transport already knows (a media type, a length). Leaning: no - the type is the key and a
   decoder that cannot read the bytes throws. Settled by: a second decoder for an existing result type
   (`ImageData` from an SVG-only path, `AudioClip` from a playlist format) that genuinely needs to
   decline.
2. **Should a transport still be allowed to see the result type?** D1 removes the ability to refuse a
   URI for one type and accept it for another. If an application ever needs it, the cheapest shape is a
   transport that claims by URI *and* an optional `Type` parameter on `TryCreateFetch` for transports
   that were registered to care - additive, and it does not put imaging in `.Http`. Settled by: a real
   transport with a per-type policy.
3. **Where exactly does the bounded cache go, and what is its bound?** A decorator over
   `IAssetTransport` keyed by URI is the leak-free answer (D7); the bound (count, bytes, or both) and
   whether it shares in-flight requests are open, and they are measurable on the demo page - forty
   rows of one tile, counting requests with and without it. Settled by: that measurement, which is the
   first thing to do if the duplicate-request cost (risk 1 below) turns up in a real application.
4. **Does a streamed clip need a connection budget that survives detach?** D8 releases the slot at
   handover, so the per-host limit stops counting open streams. A wrapper stream that held the slot
   until it closed would restore the count but reintroduce the song-blocks-images stall. Settled by: an
   application that streams several tracks from one host and also shows images from it.
5. **Is `Timeout` the right meaning once the body is streamed?** D3 keeps it a total deadline for the
   bytes the framework reads, because changing it to an inactivity timeout would silently change what
   an existing option means. Settled by: a slow-body test - a handler that dribbles a body for longer
   than the timeout - and a decision about which failure a developer expects.
6. **Does `AssetContent` need `Length` or `MediaType`?** A duration estimate for streamed audio wants
   `Content-Length` (`AUDIO-FORMAT-PLAN.md` open question 6), and a decoder that knows the media type
   could route earlier. Leaning: not yet; additive.

## Staging

Each stage ships, leaves every package usable, and is independently reviewable. Stage 0 is the
invasive one and is behaviour-preserving *apart from D7's cost*, which is why it comes first and why
its tests assert the cost rather than pretending it is absent.

| # | Stage | What proves it | Size |
|---|---|---|---|
| 0 | **The seam, with images on it.** `IAssetTransport`/`IAssetFetch`/`AssetContent`/`IAssetDecoder`, the composed `AssetLoader<TResult>`, the cross-product provider, `AddAssetTransport`/`AddAssetDecoder`, `HttpAssetTransport` (no map, no bytes, slot released at handover, timeout on the content), `HttpAssetFetchHandle`, the timeout wrapper, the `.Http` `.csproj` losing core, the new `.Imaging` package with `ImageAssetDecoder` and `AddHttpAssetLoading()`, the demo's `demo://` transport, and `IAssetLoaderFactory` with its generic form deleted. | every assertion in the existing `Kolvir.Feature.AssetLoading.Tests` suite passes, with only its test-support types rewritten for the new seam - the manager, ordering, availability, cancellation, re-entrancy, lifetime, result disposal, threads, snapshot and `SourceUri`/state-machine/priority assertions are untouched; the demo's `asset-loading` page runs on its own transport with the same start order and the same gate readout; an image loads end to end over a fake `HttpMessageHandler` through `AddHttpAssetLoading()`; a transport claiming a URI with no decoder answers false, a decoder with no claiming transport answers false, and the first claiming transport wins over a second; **two handles on one URI make two requests and two independent decodes** (the D7 cost, replacing `HttpAssetLoadSharingTests`); cancelling one of them leaves the other's stream open and readable; a per-host limit of one admits the first of two identical URIs and starts the second only when the first request ends; `AssetContent` detaches once, refuses a second detach, closes on dispose when owned, does nothing on dispose after a detach, and closes when a decoder throws; a body that dribbles past `Timeout` fails the decode rather than hanging; the `.Http` assembly no longer has a core reference (compiler). | ~1,300 / ~750 |
| 1 | **Audio.** `Kolvir.Feature.AssetLoading.Audio` with `AudioAssetDecoder`, `AddAudioAssetDecoding()` and `AddHttpAudioLoading()`; detach-on-stream, always `LeaveOpen = false`. | a WAV over a fake handler becomes a buffered clip (`IsStreamed == false`) and the loader has already closed the stream when `LoadAsync` returns; an MP3 over a fake handler becomes a streamed clip (`IsStreamed == true`) whose stream is still readable after `LoadAsync` returns, and disposing the clip closes it exactly once; a recording stream proves the response is closed when a streamed clip is disposed and when a buffered one is loaded; cancelling before the first bytes returns cancelled with nothing left open; a second `Start` on the loaded clip still throws (the audio package's own rule, reasserted through the asset path); `AddHttpAudioLoading()` after `AddHttpAssetLoading()` registers one transport and both decoders. | ~350 / ~300 |
| 2 | **The structural test, and the documents.** `TransportIsTypeAgnosticTests` (the reference set, the type names, the `IAssetLoader<string>` over HTTP), the `.Http` diff-empty evidence for stage 1 recorded in the pull request, and the final reconciliation of `ASSET-LOADING.md` against what landed. | the reference-set test fails when the core `ProjectReference` is temporarily put back, and passes when it is removed; `IAssetLoader<string>` over HTTP returns the body's text through the real manager; the `Image` integration still needs no edit; `git diff --stat dcb5ea21..HEAD -- src/features/Kolvir.Feature.AssetLoading.Http/` is unchanged across stage 1's commits. | ~120 / ~250 |

What lands in which document: the `ASSET-LOADING.md` amendments are part of **this** pull request, in
the future tense where the code does not exist yet, because a documentation-only change is not allowed
to leave a reader believing the fused design is current. Stage 2 reconciles the tenses and deletes the
"planned" notes.

## Risks

Ordered by how likely each is to sink the work rather than by how alarming it sounds.

1. **Duplicate work becomes queued work, and the queue's ordering makes it visible (D7).** Forty rows
   of one icon, three requests per host: today one fetch and thirty-nine attachments; after the split
   the other thirty-nine are requests too, and thirty-seven of them queue behind the three in flight
   and ahead of a genuinely new image at equal priority. The failure is not wrong output, it is latency
   for something that is genuinely on screen, which is the exact failure the priority queue exists to
   prevent. The mitigations are named and none is built: the transport-decorator cache (open question
   3) and the demo measurement that says whether it is worth building. **This is the risk I would put
   money on**, and it is the one place where I think decision 1 is the right call for the seam and the
   wrong call as a resting state.
2. **Stream ownership will be got wrong once, expensively.** Four rules (D4) and one of them - "detach
   and then throw" - is a leak that only shows up as a stuck connection. Mitigations: the content is
   the only owner and detaches once, the clip owns the streamed case and closes it, and there is a test
   per path in each decoder stage rather than one test for "ownership" in general.
3. **The timeout is the subtlest regression in the plan.** It stops covering the body the moment the
   body is read elsewhere (D3), and the two wrong answers are a hang (no wrapper) and a cancelled song
   (a wrapper that outlives the handover). Mitigation: the wrapper is in the transport, its lifetime is
   the content's, and stage 0 has a dribbled-body test that fails on the hang and an assertion that a
   detached stream is not cancelled by a short timeout.
4. **A transport registered without its decoder answers false, and the application sees a
   `NotSupportedException` from the control integration.** This is the legitimate state §2.2 describes,
   but it is now one call away instead of impossible: the two halves are separate registrations. The
   conveniences (`AddHttpAssetLoading()`, `AddHttpAudioLoading()`) register both, and the integration's
   existing error already names the URI and the missing services.
5. **The `.Http` package becomes a compile-time wall that invites a shortcut.** The temptation when a
   transport "just needs one thing" from core is an `object`, a `dynamic`, or a re-added reference.
   `dynamic` would also break AOT. The structural test is the backstop and the diff-empty rule for
   stage 1 is the social one.
6. **Test churn hides a guarantee.** The sharing suite is rewritten rather than deleted, and the
   "completed fetch leaves no bytes" test becomes a content-disposal test - so the stage-0 review has
   to check that every assertion in the old file has an heir. The list is short: bytes released, slot
   released, abort on last handle leaves (that one has no heir because the situation cannot arise).
7. **A streamed clip holding a connection the limit does not count (D8, open question 4).** The
   opposite failure to risk 1: not too many requests but an uncounted one. Bounded by the application's
   own playback lifetime, and recorded so a "why is the server seeing more connections than my limit"
   question has an answer on the page.
8. **Two packages that both think they own `AddHttpAssetLoading()`.** The name moves, so a
   documentation search finds the old location. The stage-0 change is a rename in one package and an
   addition in another, and the `ASSET-LOADING.md` §2.2 rewrite is where a reader lands.

## What this must not preclude

Nothing here is work. It is the list of things that are cheap now and structural later.

1. **A bounded cache over a transport.** `IAssetTransport` is public and the transport returns a
   stream, so a decorator that keeps bodies and returns a `MemoryStream` per fetch plugs in without
   touching the transport, the decoder or the provider (D7, open question 3).
2. **A second kind of transport.** A file, an embedded resource, a `data:` URI, an in-memory byte
   array: each is `TryCreateFetch` plus a stream, and none of them needs a result type.
3. **A second kind of result.** `IAssetDecoder<TResult>` is public and thin, so a serializer-backed
   decoder, `SKImage`, a decoded `byte[]` or a structure from a `.json` asset is one registration. The
   `IAssetLoader<string>` test in stage 2 is the proof that nothing in the pipeline assumes imaging.
4. **Async disposal.** `AssetContent` is `IDisposable`; an `IAsyncDisposable` overload is additive and
   the composed handle is already `async`.
5. **An application's own decoder for our transport.** Five lines, no package: the shape is
   `images.LoadFromStream(content.Stream)` or `audio.OpenAsync(content.Stream, ...)`, and the
   detach rule is the only thing to get right (D4).
6. **A connection budget that outlives a detach.** The slot is currently released at handover; a
   counting wrapper stream is the additive answer if open question 4 settles that way.
7. **Per-request priority, unchanged.** It never left the handle, and the split did not move it.

## As built, and where this plan was wrong

Recorded in the register this document uses: a decision that landed differently says so, and a claim that
turned out to be false is corrected rather than quietly left standing.

- **D12's mechanism for the reference check does not work on its own.** `GetReferencedAssemblies()` lists
  an assembly only if its **types are used**, so a bare `ProjectReference` to core leaves no trace in the
  metadata at all: the reference-set test keeps passing while the door is open. Verified by putting the
  reference back without using it and watching the check pass. The shipped test therefore also parses
  the package's `.csproj` and asserts directly that it references no `Kolvir.csproj`, which is what makes
  the project file the lock D12 says the test is; the reflection check is what catches the reference
  coming back *with* a type behind it, and both were verified by reintroducing the regression and
  watching them fail. The staging table's claim that "the reference-set test fails when the core
  `ProjectReference` is temporarily put back" is true only in the second, realistic form.
- **"`git diff --stat dcb5ea21..HEAD` is empty across stage 1" cannot hold as written.** `dcb5ea21` is the
  pre-split commit, and stage 0 is where `.Http` is necessarily rewritten - D11's own file table lists the
  renames. The property the plan means, and the one the shipped evidence measures, is that the diff over
  that directory is empty across **stage 1's commits**: stage 0's commit to the next, zero lines.
- **The audio decoder takes `IAudioEngine`, not `AudioClipFactory`.** D10's sketch names the factory, but
  `AddAudio()` registers the engine and not the factory, and `IAudioEngine.OpenAsync` is the public member
  with the same shape. The decoder also needs the engine's format list, so the registration has to reach
  it; binding to `AudioClipFactory` would have meant a new public registration method in the audio package
  for no gain.
- **`AssetContent` needs one public member the sketch does not name.** D3 and D8 require the transport to
  learn when its content left it - on disposal or on a detach - and the sketch's five members give it no
  way to. The shipped type has a constructor overload taking two callbacks, `released` and `detached`,
  documented as the seam a transport of one's own uses (and therefore not API invented for a sibling
  package). It is the one place the shape in "The shape of the seam" and the shape in the tree differ.
- **The `Image` integration's suite drives a stub `IAssetLoaderProvider`, not a transport.** D13 says
  `ImageSourceLoadingTests` passes with no edit, and it does - but only because the stub stands at the
  provider, which is the member the integration calls. A suite rewritten around a transport and a decoder
  would have had to edit every one of its assertions, because the loaders it drives by hand
  (`FakeAssetLoader`) would no longer be the objects the manager receives. The pipeline behind the
  provider is covered by the HTTP suite and by the demo page instead.
- **No separate `Kolvir.Feature.AssetLoading.Imaging.Tests`.** The image path end to end is the existing
  HTTP suite, which is where the fake transport already lives; a second assembly would have held copies of
  the same tests. The audio decoder does get its own, because nothing in the HTTP suite can produce a clip.
