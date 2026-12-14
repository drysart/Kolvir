# HTTP asset cache and in-flight sharing

Status: stages 1-3 shipped; stage 4 remains.

This is phase 1 of the caching work: a cache at the HTTP transport layer, and one in-flight
request per URI shared by every consumer. Phase 2 (decoded assets in a weak-reference cache) is
deliberately outside this document; `ASSET-TRANSPORT-SPLIT-PLAN.md` D7's open question 3 names the
decorator seam this plan fills.

## Why

Every session change re-fetches the same avatars and the same emotes. A switch abandons ~200 loads
and queues ~200 more; each is a network request for bytes that were fetched minutes ago
(`ASSET-MANAGER-PLAN.md`, "the workload that broke it"). Two costs follow: the network round trip
itself, and the server's capacity being spent twice on the same object.

The other half is that the transport's concurrency rules are per *request*, and a request is one
handle. Two controls showing the same URL are two slots and two fetches
(`ASSET-TRANSPORT-SPLIT-PLAN.md` D7). That was a recorded consequence rather than a design - the
note says so - and it is the thing this plan removes.

## What it must not break

- **Cancelling a load stops the work.** Non-negotiable, as in the manager plan. A shared request is
  ref-counted: one consumer cancelling leaves the request running for the others, the last one
  cancelling aborts it. A single consumer cancelling aborts immediately, exactly as today.
- **A fetch is one stream, and a stream has a position.** Sharing must not hand two decoders the same
  `Stream`; each consumer gets its own.
- **The transport hands out streams before the body is complete.** A decoder reads a prefix and may
  detach (an audio clip). Nothing in this plan may require the body to be buffered to the end before
  the first byte is readable.
- **The gate stays advisory and the limits stay the transport's.** A cache hit is a load that needs no
  network slot and must not be held up by one; a cache miss is a request that counts like any other.

## Decisions

### C1. A decorator in the Http package, not a change to the seam

`IAssetTransport` already says the seam for a cache is a decorator over the interface. This plan is
that decorator, registered in the Http package above `HttpAssetTransport`:

```
IAssetTransport (cache decorator)
  ├─ hit, fresh           → a stream over the cache file, no network, no slot
  ├─ hit, stale + validators → conditional request; 304 → refresh and serve from disk
  ├─ miss, another fetch in flight for this URI → join it, get our own stream
  └─ miss, nothing in flight → start one: fetch, write to the cache file as bytes arrive,
                               serve every joiner from that file while it grows
```

HTTP concepts (`Cache-Control`, `ETag`, `Last-Modified`, `Vary`, `304`) stay in the HTTP package; the
manager, the decoders and `IAssetTransport` itself do not learn about caching.

### C2. A shared fetch is a file being appended to, with readers that can lag

This is the part that replaces "buffer the whole body". An in-flight fetch writes the response body
into its cache entry's file as it arrives. A consumer's stream reads from that file at its own
position, and when it reaches the end of what has been written and the body is not finished, it waits
until more bytes arrive (or the fetch ends/fails/cancels).

- **Bytes are written once and read N times.** A joiner that arrives mid-download starts at 0 and
  reads what is already there without a second request.
- **Streaming is preserved.** A decoder that only needs a prefix waits for that prefix, not the file.
- **A finished fetch is already a cache entry.** No second copy on completion: the file that was
  served is the file that is stored. The only work left at completion is writing the metadata sidecar
  and promoting the entry from in-progress to cached.

The reader is a `Stream` that reports its own position, refuses to seek (the file is still being
written elsewhere; nothing in the current decoders seeks), and fails with the fetch's exception if
the download failed. `Length` is known once the response's `Content-Length` has been read and the body
has completed; before that it is not reported.

### C3. Only cacheable responses are shared and stored

Whether a response can be cached is decided from its headers (`Cache-Control`, `Expires`, `ETag`,
`Last-Modified`), as HTTP defines it. A response that cannot be cached (`no-store`, or nothing that
would make it reusable) keeps today's behaviour: its own request, its own stream, nothing on disk.

That is why the rule the user gave - "for requests that can go to the disk cache, at least" - is the
whole rule: sharing is implemented as "everybody reads the file the one request is writing", and the
file only exists for cacheable responses.

Sharing of a non-cacheable response would need an in-memory tee instead of a file, which is a
different mechanism for a case that exists mostly for `no-store` and for authenticated responses.
Deferred, not designed against.

### C4. Freshness, revalidation and what is stored

- **Fresh** (within `max-age` / `Expires`): served from disk, no request at all.
- **Stale with a validator**: conditional request (`If-None-Match` / `If-Modified-Since`). `304`
  refreshes the entry's metadata and serves the stored bytes; `200` replaces the body.
- **Stale with no validator**: a normal request, replacing the entry.
- **`Vary`**: the cache key is the URI plus the request headers that `Vary` names. This transport
  sends a fixed `User-Agent` and nothing else of its own, so in practice the key is the URI plus the
  `User-Agent` the options carry - but the key is built from `Vary` rather than assumed.
- **`Cache-Control: no-store`** is never written to disk. **`private`** is cached: this cache belongs to
  one application's own use of its own disk, which is what `private` means in HTTP's shared-versus-
  private distinction. There is no shared cache across applications (see the assumption below).

### C5. The disk store is flat, self-describing and prunable

- **Layout**: one directory, configurable, set on a new `HttpAssetCacheOptions` (registered with the
  cache). One file per entry as `<key>.body` and `<key>.meta`, `<key>` being a hash of the cache key.
  The `.meta` sidecar holds the URL, the response headers that matter (validators, freshness, length,
  `Vary` values), the size and the last-access stamp.
- **The directory is the index.** Startup reads the metadata files; no separate index file that can
  disagree with the entries. A body missing its metadata (or the other way round) is an orphan and is
  deleted.
- **Size**: `MaxBytes` on the same options object, mutable like `HttpAssetTransportOptions`' limits so
  it can be changed while the application runs. A write that would take the directory over the limit
  prunes entries in least-recently-used order until it fits; the entry being written is not pruned.
  An entry larger than `MaxBytes` on its own is served but not stored.
- **Last access** is updated in the metadata at most once per entry per run (a stamp, not a write per
  read), which is enough for LRU ordering and avoids a disk write per hit.
- **In-progress entries** are named so that a crash leaves an obvious orphan: temp files are pruned
  at startup, and a reader attached to one keeps it alive until it closes.

### C6. The cache is opt-in, and its options are its own

`AddHttpAssetCache(directory, maxBytes)` in the Http package registers the decorator above the HTTP
transport. An application that does not call it gets exactly what it has today. The options object
(`HttpAssetCacheOptions`) carries `Directory`, `MaxBytes`, and a way to disable caching for a request
that should never be stored (for example an authenticated audio stream), following the shape and
threading rules `HttpAssetTransportOptions` already documents.

**The directory is required, and has no default.** `AddHttpAssetCache` refuses a missing or empty
directory rather than inventing one: the library has no opinion on where an application keeps its
files, and a cache that writes to an unexpected place is a worse default than one that does not
compile. `MaxBytes` is required for the same reason - an unbounded cache is a disk leak nobody chose.

### C7. Slots are counted per network request, not per handle

A cache hit takes no slot: no network, no capacity. A shared fetch takes one slot, not one per
consumer, and gives it back when the body has finished being handed to the cache (as `AssetContent`
disposal does today). That is the change D7 recorded as a consequence and this plan removes.

The gate stays advisory: a handle whose request would be a cache hit answers `CanLoadNow` true
without asking the transport; one that would be a miss asks the transport's gate as it does now.

## Rejected

| Alternative | Why not |
|---|---|
| Buffer the body in memory, then hand out streams over the buffer | Loses streaming for clips, doubles memory, and the buffer is not the cache entry so every cached response is written twice |
| Share a non-cacheable response with an in-memory tee | A second mechanism for the `no-store`/authenticated case; not designed against, and the user's rule already scopes sharing to cacheable responses |
| Cache at the manager layer | The manager knows URIs but not HTTP headers, and its requests are typed by result, not by bytes |
| In-memory cache only | Defeats the point across runs: a session switch re-fetches the same avatars after a restart |
| Let a joiner start its own request when it arrives mid-download | Two requests for one object is the thing being removed |
| Keep in-flight loads running after every consumer cancels | The rule from the manager plan: cancelling stops the work |

## Stages

| # | Stage | What proves it |
|---|---|---|
| 1 | **Shared in-flight fetch (no disk).** One request per URI, joiners get their own stream over the growing body; ref-counted cancellation. **Shipped.** | Two handles on one URI make one request and both read the same bytes; one cancelling leaves the other complete; the last cancelling aborts the request; a joiner arriving mid-body reads from 0 |
| 2 | **Disk store + freshness.** Directory, metadata sidecars, `max-age`/`Expires`, LRU under `MaxBytes`, restart survives. **Shipped.** | A fresh entry serves with no network call (the fake handler counts zero); restart serves the same entry; LRU prunes the least recently used until the limit fits; `no-store` is never stored |
| 3 | **Revalidation.** Conditional requests, `304`, `Vary` in the key. **Shipped.** | An expired entry with an `ETag` revalidates with `If-None-Match`; `304` refreshes metadata and serves stored bytes without reading a body; `200` replaces the body; `Last-Modified` revalidates with `If-Modified-Since`; `Vary` separates two entries |
| 4 | **Options and registration.** `AddHttpAssetCache`, `HttpAssetCacheOptions`, per-request opt-out. | Registering the cache is opt-in; an application without it behaves exactly as today; the suite covers the disabled path |

Each stage lands on its own and leaves the packages usable.

### Stage 1 notes, from a first attempt that had to be reverted

The first cut of stage 1 replaced `TimeoutStream` with the shared reader on the initiating fetch and
hung the Http suite. Two things it got wrong, both worth keeping in front of the implementer:

1. **`TimeoutStream` is not just a timeout.** It owns the deadline *and* the detach seam: a decoder
   that detaches takes a stream with no deadline on it (`ASSET-TRANSPORT-SPLIT-PLAN.md` D3). Removing
   it from the path the consumer reads made every detached-clip test read from a stream that waits
   forever. The pump should read through a `TimeoutStream` of its own (so the deadline and the disarm
   semantics stay exactly as they are) and the consumer side should be only the shared reader.
2. **A synchronous `Read` over a `TaskCompletionSource` is a deadlock waiting for a test.** The fake
   handler in the suite supplies bodies from the test's own thread; blocking `Read` on a signal the
   test thread is about to satisfy deadlocks. The consumer read path needs to be async first
   (`ReadAsync`), with the sync `Read` good only for bytes already in the buffer.

Neither blocks the design - they are the two things to get right before the rest of C2 is worth
testing.

## Risks

1. **A reader waiting on a body that never finishes.** A fetch stalled on the network holds its readers
   until the timeout; the existing timeout applies to the fetch, and a reader wakes on its failure
   rather than waiting forever. This is the case to test first.
2. **A file being read while it is being written.** Reader/writer coordination is the whole of C2 and
   the place a race costs correctness rather than speed.
3. **Eviction while a stream is open.** An entry that a decoder is still reading must not be pruned
   underneath it; the open handle keeps the file alive on every platform this runs on, and the entry is
   marked to skip until its readers close.
4. **Disk failures are not load failures.** A cache that cannot write is a cache miss, not a failed
   load: the fetch continues and the bytes go to the consumer.
5. **Two processes on one directory is not supported.** The directory belongs to one application
   instance: the plan assumes no concurrent writer, and stores last-access and size accounting in memory
   as well as on disk. Metadata writes are still atomic (write-temp-and-rename) and a half-written body
   is still an orphan at startup, but the cache is not made coherent between processes because it is
   not a shared cache.

## Open

None. The two questions this section held are resolved below.

## Resolved

- **Default cache directory and size** - no default directory. The caller supplies it; `MaxBytes` is
  the caller's too. A missing directory is refused rather than defaulted.
- **`private` responses** - cached. This is a single application's own cache on its own disk, which is
  the case HTTP's `private` permits, and a shared cache directory is not supported at all.
