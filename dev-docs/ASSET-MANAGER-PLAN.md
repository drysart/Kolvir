# The asset load manager plan

## Why this document exists

`ASSET-LOADING.md` describes a manager that is single-threaded *because* it is UI-thread state, walks
once per notification, and finds its next request by scanning the queue. Each of those three was a
defensible choice for a queue with tens of entries, and the document says so in the same breath as the
cost: section 3.7 justifies walking per notification with "for a queue that is usually idle", and
section 3.12 puts the whole manager on the UI thread because "the queue is UI-thread state, like the
control tree".

An application with 202 avatar images per channel view is not "tens of entries", and its queue is not
"usually idle". A session change in that application abandons all 202 and enqueues 202 more, which
turned those three choices into, respectively, ~15,600 queue walks per switch, ~90 ms of UI thread per
switch, and a debugger-visible stall of five to thirteen seconds. This document records what was
measured, which decisions are being replaced, and in what order - because the fixes are separable and
the cheap two are independent of the expensive one.

**What is not being replaced.** The priority queue, FIFO within a priority (3.6), advisory gates that
do not reserve (4.2), per-host and total limits, a slot released at the handover, the transport/decoder
seam (`ASSET-TRANSPORT-SPLIT-PLAN.md`), cancellation answered to the caller, and the snapshot. Every
one of those survived contact with the measurement; none of them is implicated below.

## The workload that broke it

Measured on `drysart/KolvirManualTest` @ `b5e6ef3` against the `0.0.2-test.56` code
(`develop` @ `a3d2395c`), with one hardcoded avatar URL standing in for every image:

| property | value |
|---|---|
| window | 1480 x 840 |
| `Image` controls in a channel view | ~202 (user list rows plus message avatars) |
| sessions | 2, switched every 2.5 s |
| avatars | real `static.f-list.net` over HTTPS, one URL for all of them |
| transport limits | `MaxConcurrentRequests` 12, `MaxConcurrentRequestsPerHost` 6 |
| build | Release |

Measurements were taken from three probes, all temporary and none of them in this tree: a
`FirstChanceException` counter split by thread, a frame-marker timeline on `UiHost`, and a counter
around `StartWhatCanStart`.

## What the measurements say

### 1. The walk rate is per notification, and one change is many notifications

| per session switch | measured | counted by trigger |
|---|---|---|
| `StartWhatCanStart` invocations | ~15,600 | 19,450 |
| queue entries examined | ~2.2 million | 2,550,000 |
| time inside walks | ~90 ms, all of it on the UI thread | |
| worst single walk | 6.25 ms | |
| deepest queue during the switch | 197 | |

Cumulatively: 38,240 walks / 5.1 M scans / 354.7 ms after the first switch, 116,161 / 15.4 M / 805.6 ms
after the fifth.

The two columns are two runs of the same probe app, and the difference between them is the harness build
rather than the phenomenon; what matters is that both agree on the order of magnitude, and the second
column is the one the stage-1 before/after was taken from.

Section 3.7 names five triggers - one walk per enqueue, per completion, per cancellation, per priority
change and per `CanLoadNow` change - and defends it on the grounds that the events are sufficient and a
poll would cost more. The events *are* sufficient. What the defence does not say is how many events one
change produces, and the obvious reading of it - that `Kolvir.Feature.EffectiveInView` re-confirming each
image's priority once per layout pass is what makes 200 images into ~20,000 walks - is **wrong**. Counting
the walks by trigger (the right-hand column's run) says:

| per session switch | walks |
|---|---|
| availability notifications (`CanLoadNowChanged`) | **19,060** |
| `LoadAsync` | 202 |
| completions | 192 |
| queued cancellations | 3 |
| reorders | 0 after the first stage, and they were not the bulk before it |

98% of the walking is one trigger, and the arithmetic is the transport's: `MaxConcurrentRequestsPerHost`
is 6, so one freed slot admits one start, and `HttpAssetTransport.NotifyHostWaiters` tells *every* handle
waiting on that host that its gate may have opened. One completion therefore arrives as ~100
notifications, and each was its own scan of a queue 200 deep. The manager's walk asks every queued
request's gate anyway, so 99 of those 100 notifications told it something its next walk would have read
for itself.

### 2. The queue is not "usually idle", and the scan assumes it is

`StartWhatCanStart` walks the whole queue looking for the first request whose gate is open, starts it,
and **restarts the scan from the top** - deliberately, because a start changes the gates (4.2) and the
next decision has to reflect it. That is `O(k x n)` for `k` starts over a queue of `n`, and `n` is
pinned near 200 for as long as a screen's avatars are loading, because the per-host limit is 6 and the
rest are queued.

The scan's own remarks say the queue is "tens of entries, so the scan is cheap, and it is the shape that
is correct first (section 3.7 names the index to add if it ever stops being cheap enough)". It has
stopped.

### 3. Being on the UI thread is a requirement the manager never had

The manager needs *serialization*, not the thread that paints. Section 3.12 gives it the UI thread and
`EnsureUiThread` enforces it. The consequence is that all ~90 ms of walking above, every completion's
`ApplyCompletion`, every `Discard`, and 113 of the cancellation exceptions below land on the thread that
is trying to lay out and paint a new session - whose own budget for that work is 110-140 ms.

### 4. Abandonment is exception-shaped, and a debugger pays for each one

| per session switch | first switch | later switches |
|---|---|---|
| `TaskCanceledException` | ~215 | ~80 |
| `IOException` (aborted bodies) | ~30 | ~15 |
| of those thrown **on the UI thread** | ~113 | ~32 |

Cumulatively: 245 first-chance exceptions after the first switch, 435 after the third - so ~95 per switch
once the pattern settles, and the first is the worst because a fresh mount has all 202 loads in flight
at once.

Cancelling a queued request answers the caller inside `Cancel()`, and the caller's `await` throws
`TaskCanceledException`; the aborted fetch throws as well. With no debugger attached those are nearly
free. A debugger is notified of every first-chance exception and processes them serially, so emulating
that cost at 5 ms serialized per event produces exactly the reported symptom:

| | frames |
|---|---|
| no per-exception cost | 83, 194, 206 ms (max ~200, mean ~90) |
| 5 ms serialized per exception | 83, 194, 671, **4,975, 12,698 ms**, UI thread unanswered for up to 4,961 ms |

The emulation is not arithmetic - 95 to 245 events at 5 ms does not add up to 12.7 s on its own, because
the gate is global and threads queue behind each other as well as paying for their own event - so treat
the constant as a shape rather than a calibration. **The emulation is an emulation**: no stack from the
real debugger was captured. It should be re-measured against a real debugger before stage 4 is judged -
but the counts themselves are counted, not estimated.

## The shape of the replacement

```
  UI thread                              manager thread (single, pooled)
  ---------                              -------------------------------
  LoadAsync(loader)  --- post --->        queue: one priority order
     returns Task                            index: what can start (fed by the gate)
     (caller's await resumes on the           walk: take the best startable, start what fits
      caller's own context)                 completion: answer the caller
                                            cancellation: answer, drop, walk
                                          results applied by the caller, on its context
```

The caller keeps its own context. What moves is the queue, the walk, and the bookkeeping around a
completion - none of which touches a control.

## Decisions

### M1. The manager owns a single-threaded dispatcher, and it is not the UI thread

A dedicated `SynchronizationContext` over a single long-lived thread (or a strictly serialized loop on
a pooled thread) performs every queue operation. All manager state stays confined to that thread, so
nothing here needs a lock - the property section 3.12 was protecting is preserved, and the thread it is
preserved on changes.

`EnsureUiThread` becomes `EnsureManagerThread` with the same shape of contract: `LoadAsync`,
`Snapshot` and the loader-provider calls must be made from the manager's own surface, and a call from
another thread is refused with a message saying so.

**Rejected: keep the UI thread and only coalesce (see M3).** It removes most of the walking but leaves
every completion, every `Discard`, and any future bookkeeping on the paint thread. The measurement above
shows ~90 ms of walking alone; a fix that leaves the thread in place has to be revisited whenever the
queue grows again.

### M2. `LoadAsync` posts and returns; it does no work on the caller's thread

On the manager thread: insert, request a walk, return the caller's task. The caller's `await` resumes on
the context it awaited from, which for the control integration is the UI thread - unchanged, and that is
the point: results reach controls on the UI thread, decisions do not.

This makes `LoadAsync` cheaper than today (a post, not an insertion plus a walk) and it means the
caller's thread never runs manager code, including when a cancellation is answered.

**Consequence to state plainly:** the caller's continuation is now always a post, never inline. Today it
is inline when the completion happens on the callers' own thread, which is the re-entrancy section 3.8
documents ("the re-entrancy the walk has to survive"). Surviving re-entrancy is replaced by not having
it: nothing the manager does on its own thread can re-enter it, and nothing a caller does on the UI
thread can block it.

### M3. A change requests a walk; it does not perform one

One pending-walk flag, drained once per turn: the first notification marks the queue dirty and drain,
the rest mark it dirty again, and one walk runs. This keeps 3.7's "the manager never polls" - the
trigger is still an event, and the walk still happens because something changed.

**Measured, and it did not go the way this decision assumed.** The first implementation removed the walk
from a reorder (the obvious suspect: `EffectiveInView` re-confirms a priority per image per layout pass)
and left notifications walked as they arrive. The harness read 19,450 walks per session change before and
19,600 after: no change at all. Counting the triggers instead of guessing gave the real distribution -
**98% of the walks were availability notifications** (~19,060 of 19,450, for ~200 loads), not reorders.
The arithmetic is the transport's: a per-host limit of six means one freed slot admits one start, and
`HttpAssetTransport.NotifyHostWaiters` tells *every* handle waiting on that host that its gate may have
opened, so one completion becomes ~100 notifications and ~100 scans of a 200-entry queue.

So coalescing has to apply on the UI thread as well, not just to notifications that arrive from a pool
thread, and that is what ships: `ScheduleWalk` posts a single drain per turn. The cost is that a caller on
the UI thread no longer sees the effect of its own gate notification when it returns - it sees it when the
loop next turns, which is what every application already lives with for a load that starts as a fetch
finishes elsewhere.

| per session change | before | after |
|---|---|---|
| walks | 19,450 | **640** |
| queue-entry reads | 2,550,000 | **65,000** |
| availability notifications | 19,060 | **186** |
| loads started, completions | ~200, ~192 | unchanged |
| worst frame | 155 ms | 155 ms |

Removing the reorder walk is kept anyway: it is correct (a walk ends only when nothing can start, so a
reorder cannot make anything startable) and it is free. It just was not the win.

640 is not "single digits", and the remainder is the honest floor of one walk per load-time event: an
enqueue, a completion, and the drain its freed slot asks for. What is left to attack is the *cost* of a
walk rather than its count, which is M4.

### M4. Scheduling reads an index of what is startable, fed by the gate's own notification

The manager has no notion of a host, and must not gain one: `IAssetLoader` exposes priority, `CanLoadNow`
and two handler pairs, and "host" is a transport concept (`HttpAssetFetchHandle` counts per host) whose
promotion into the manager would undo the type-agnostic seam. So the index cannot be per host. It is
per *answer*: **the walk reads a set of requests whose loader last said they could start, maintained
from `CanLoadNowChanged`.**

- `_startable` is ordered by the same key as the queue - priority descending, then submission order - so
  its first entry is the best startable request, and `3.6` is the structure's own order rather than a
  rule the walk enforces.
- Every entry is **re-read** before it is started. `CanLoadNow` is advisory (4.2) and a slot may have
  been taken since the notification, so a stale entry is dropped from the index rather than trusted.
- A walk that finds nothing startable **checks the head of the queue directly**. That is the backstop
  for a gate that opened without a notification: without it, a missed event would mean a request that
  never starts - an image that never appears - rather than a slow one. With it, a missed event costs one
  `CanLoadNow` read per walk.
- 4.2 is preserved for the same reason as before: the walk still *chooses* by priority among what could
  start, rather than reserving capacity to whoever asked first.

The index is derived state, and that is its risk: if a notification is missed and the head is not the
starved request, nothing retries. The mitigation is the same notification contract 3.7 already relies on
- a gate opens only because a load finished or a limit was raised, and both raise - plus the head
backstop above, plus a test that opens a gate *without* raising and asserts the head still starts.

**Corrected after review: a notification is about the host, not the sender.** The first version fed the index one sender at a time, which is wrong for the same reason stage 1 was: a per-host limit is one number shared by every handle waiting on the host, and the transport raises from whichever handle it likes. A queued request whose gate opened because *another* handle raised stayed out of the index, so it was only found when it happened to be the head of the queue - which is how a visible request lost its place to a background one. The index is now rebuilt from the queue once per walk that follows a notification (_gatesDirty), which is one read per queued request per notified walk, not per notification.

**Measured.** [Stage 2 below](#stage-2-in-detail-the-startable-index) is implemented and reads as predicted:
the per-switch queue-entry reads fall from ~2.55 million to ~42,000, in three parts - ~20,200 to re-read the
entries the index offered and found stale, ~640 to ask the head of the queue when the index is empty, and
~202 to index each submission. Twenty thousand notifications now cost one set operation each instead of one
pass over the queue each.

`_queue` stays a `List` and `IndexFor` stays a scan: insertion is once per request (~19,300 entries
examined per switch, which was invisible under the 2.55 M and is now the second-largest term), and the
scan this decision removes is the one that ran per *start*.

### M5. Cancelling a load stops the work, and cancelling must be cheap

**The rule, and it is not negotiable: when a load is cancelled, the load's work stops.** A request the
application has abandoned - a URI replaced, a control gone, a conversation closed - is a request to
stop. Nothing in this plan keeps a load running past its cancellation, and no later stage may
reintroduce that. The mechanism is the `CancellationToken` it already is.

What this decision changes is only what a cancellation *costs*. ~200 cancellations per session change is
fine; ~200 thrown, caught and debugger-visible exceptions is not. So:

- **A queued request that is abandoned never reaches a transport.** It is removed from the queue. It
  still answers its caller as cancelled, because a caller that is waiting must not be left waiting.
- **An in-flight request is aborted, and that abort raises one exception.** That is the transport's
  exception, one per request actually running - at most `MaxConcurrentRequestsPerHost` (default 6) - and
  it is on the manager's own thread rather than the UI thread once M1 lands. It is not removable without
  lying to `HttpClient`, and it is cheap because there are six of them, not two hundred.
- **No caller-side await is forced to throw.** The control integration is the caller that matters, and
  it currently awaits the manager's task from the UI thread: ~113 of the ~245 exceptions in the first
  measurement were thrown there. A caller observing cancellation either awaits (and throws) or
  subscribes (and does not); M6 takes the second for the `Image` integration. That is where the paint
  thread stops paying.

**Rejected: letting an in-flight load finish after its consumer has gone.** Cancelling is a request to
stop; nothing - not a warm start, not a future cache - is a reason to keep downloading. Proposed in this
document's first draft and struck on review.

**Rejected: a cache of completed results, keyed by URI, to make a re-mount free.** It would remove the
re-fetching a session change causes, but it is a different problem from the one this document exists for
(the hang is exceptions, not re-fetching), it is not cheap - `ImageData` carries per-view playback state
and owns its source, so sharing means sharing an `IImageDataSource` and changing `ImageData`'s ownership
rule in core - and it was not asked for. Struck. The library does not preclude it ("What this must not
preclude" below), and the duplicate-request cost `ASSET-TRANSPORT-SPLIT-PLAN.md` D7 accepted is still
open as D7's own open question 3.

### M6. The `Image` integration stops awaiting a cancellable task

`Task` cancellation throws at the `await`, not at the `SetCanceled`. So there are two ways a caller can
observe a cancellation: await the task and catch (throws, on the caller's thread), or subscribe to the
load and receive its outcome as a state (does not).

`ImageSourceLoadingState` takes the second. Internally, the library's own waiting - the loader's hop to
the fetch, the manager's observation of a loader's task, a decoder's task - inspects `IsCanceled` rather
than awaiting a task that may be cancelled (an `await Task.WhenAny(task)` that cannot throw, then a
branch). What stays exception-shaped is the task handed to a *caller*, because a caller that cancels is
documented to observe `OperationCanceledException` (3.9) - and the `Image` integration simply stops being
that kind of caller.

This is what fixes the reported hang, and it is worth being exact about what does and does not change:

- The work still stops. The token is still cancelled, the socket is still aborted, the decoder still
  stops reading. Nothing about the semantics moves.
- The exception that remains is the transport's abort, one per request that was actually running - at
  most `MaxConcurrentRequestsPerHost`, default 6 - not one per request abandoned.
- ~113 of the ~245 exceptions in the first measurement were thrown in UI-side code that awaited a task
  the manager cancelled. Subscribing removes those, which is the part that was stalling the paint
  thread: a debugger pays per event, and the paint thread was paying for a third of them inline.

### M7. The manager's surface does not change

`IAssetLoadManager.LoadAsync` keeps its signature, its returned task, its types, its priority and
cancellation semantics, and `Snapshot` keeps its shape and sort. `Image`'s integration, the loader
provider, the transport and decoder seams, and the audio path are untouched. An application that does
not read this document should not be able to tell the difference, apart from it being faster.

### M8. Every stage is measured on the same harness, and lands separately

The probe set above - first-chance exceptions split by thread, frame markers, walk counts - is the
measurement, and each stage records before and after in its pull request. The numbers in this document
are the "before".

## Rejected, in one table

| Alternative | Why not |
|---|---|
| Keep the UI thread; coalesce walks only | Leaves every completion, discard and future bookkeeping on the paint thread; ~90 ms of walking is only part of the cost |
| Let an abandoned load finish and land in the cache | Cancelling is a request to stop. A cache is not a reason to keep downloading, and this was struck from an earlier draft after review |
| Poll the queue on a timer | Section 3.7 is right that a poll's cost is unbounded and at a rate the application did not choose. Coalescing keeps the event trigger |
| Coalesce identical in-flight URIs in the manager | Smaller lifetime, duplicate key space, and the common case (switch away and back) still pays |
| Per-host priority lists, partitioned by a key on `IAssetLoader` | The manager is transport-agnostic: it has no host and must not gain one. A key on the seam would teach the manager what the transport counts |
| Rebuilding the startable index after every notification | `O(n log n)` per change, and a session switch raises ~200 changes |
| Move decoders into the manager thread | Decoding is CPU work that belongs on the pool, bounded by cores rather than by queue order (`ImageAssetDecoder` already runs it off the manager's thread) |
| Have callers await on the manager thread | It would put control updates there; the point of M2 is that decisions move and results do not |

## Staging

Each stage ships on its own, leaves every package usable, and is independently reviewable. The index is
listed before the dispatcher for the reasons in its detail section; that order is a recommendation, not a
dependency - either can land first.

| # | Stage | What proves it | Size (est.) |
|---|---|---|---|
| 1 | **Coalesced walks.** One pending-walk flag drained per turn, for availability notifications; a reorder stops walking. **Shipped.** | Measured: 19,450 walks and 2.55 M queue reads per session change become 640 and 65 k, with ~19,060 availability notifications collapsing to 186; the existing ordering, availability, priority and re-entrancy suites pass with the two tests that asserted the old inline answer moved to a turn; a test that raises 100 gate notifications in one turn observes one walk. See M3. | ~120 / ~260 |
| 2 | **Startable index.** The walk reads a set fed by `CanLoadNowChanged` instead of scanning the queue, re-reads each entry, and falls back to the head of the queue. **Shipped.** | Measured: queue-entry reads per session change fall from ~2.55 M to ~42 k (20.2 k stale re-reads, 640 head reads, 202 submissions), with the walk count unchanged at 640, as it should be - this stage attacks the cost of a walk, not its number. A closed gate keeps its request out of the index and a notification admits it; a gate opened *without* a notification still starts when its request is the head, and provably waits when it is not; a stale entry is dropped and the next startable request starts; 3.6's order (priority, then submission) is asserted among startable requests; a started or cancelled request is in neither structure. | ~200 / ~250 |
| 3 | **The manager's own dispatcher.** `SynchronizationContext`-backed single thread, `LoadAsync` posts, `EnsureManagerThread`, no locking added. | Every manager test passes with the manager's thread being neither the test's thread nor the UI thread; a caller's continuation still resumes on the context it awaited from; `EnsureManagerThread` refuses a call from the UI thread and from the pool with a message naming the rule; the harness shows no manager code on the UI thread in a frame trace; the ~90 ms of walk time stops appearing in frame markers. | ~600 / ~500 |
| 4 | **Cheap cancellation.** Every wait in the stack reads the task's outcome (Task.WhenAny then IsCanceled/IsFaulted) instead of awaiting a task that may be cancelled, so a cancellation is a state rather than an exception on the thread that awaited it. **Shipped** (without stage 3). | Measured on the probe app: first-chance exceptions after ten session changes fall from ~95-245 per change to 185 in total (~18 per change), and those thrown on the UI thread from ~113 per change to 16 in total (~1.6 per change); a cancelled load still answers its caller cancelled, a queued one still never reaches its loader, and the suites pass unchanged - the three places that await a cancellable task are ImageSourceLoadingState, the manager's own observation of a loader, and the loader's fetch/decode step. | ~150 / ~0 |

The one ordering constraint is that stage 4's before/after is only meaningful once something reproduces
the debugger's cost; the harness's emulation is named as an emulation in this document, and a real
debugger run should be part of that stage's evidence rather than a substitute for it.

Stage 2's detail follows; it is worked out to the level of which structure changes at which call site
because the risk is not in the idea but in the derived state staying correct.

## Stage 2 in detail: the startable index

### The structure

`_startable` is a `SortedSet<AssetLoadRequest>` of queued requests whose loader last reported that it
could start. Its order is the queue's order: priority descending, then submission order. So
`_startable.Min` *is* "the next request to start, if its gate is still open", and no rule in the walk has
to enforce 3.6 - the structure cannot express the wrong order.

The members are requests, not loaders: a request's loader is what holds the gate, and the queue is the
set of things that can be started. A loader is startable-or-not; a request is the unit the walk consumes.

### The mutable-key problem, and the one field it forces

An `ICollection<T>` over a `SortedSet` re-applies its comparer on every mutation. If the key were read
live from `Loader.Priority`, then changing a priority while the request is in the set would silently
corrupt the tree - a stale comparator state that no amount of later correctness fixes.

The key is therefore a field on the request, set at construction and changed only while the request is
*out* of the set. `AssetLoadRequest.QueuePriority` (`{ get; private set; }`, value-copy type) is the
minimum: one private setter, and `ApplyPriorityChange` removes, re-seeks, assigns, re-inserts, because it
is already the one place that has to re-position the request anyway.

That is a small widening of what `AssetLoadRequest` knows: it currently stores no ordering facts, so
`Sequence` cannot be quietly re-set by a priority change. Alternatives and why not: a comparer keyed on
`Loader` identity alone (loses priority ordering, so 3.6 leaves the structure and returns to the walk), or
an indirection through a node object (correct, more code than a value field).

### Where each structure is maintained

Six call sites, which is the whole surface:

| Call site | `_queue` | `_startable` |
|---|---|---|
| `LoadAsync` | add at `IndexFor` | insert if `Loader.CanLoadNow` |
| `StartWhatCanStart` | remove the started one | remove it (it was the one taken) |
| `OnCanLoadNowChanged(sender)` | - | insert/remove the sender's request by the notification; ignore if it is not `Queued` |
| `ApplyPriorityChange(request, priority)` | remove, re-insert | remove, assign `QueuePriority`, re-insert if open |
| `Finish(request)` | remove | remove (idempotent - it is usually already gone) |
| cancellation of a queued request | remove | remove |

`Finish` and cancellation must be idempotent against the index as well as the dictionary: both are
already tolerant of a request that is no longer queued, and the index has no room to be stricter.

### The walk

```
while (a slot is free)
    candidate = _startable.Min
    if candidate exists
        if candidate.Loader.CanLoadNow  -> remove from both, Start(candidate), continue
        else                            -> remove from _startable only, continue   // stale
    else
        head = _queue[0]
        if head exists && head.Loader.CanLoadNow -> remove from both, Start(head), continue
        break   // nothing startable; do not spin
```

Three properties this preserves:

- **4.2 stays advisory.** The walk chooses the highest-priority startable request; it never reserves a
  slot for the request that happened to ask first. A Background load that queued first still loses to a
  Visible one.
- **A stale entry costs one read, not a stall.** A slot taken since the notification makes the entry
  stale; dropping it and continuing is what turns "re-read" from a safety check into the mechanism.
- **The head backstop is the whole safety story.** If a gate opens without a notification, the starved
  request is either somewhere in the index (and unaffected) or the head of the queue (and started by the
  fallback). The failure mode it cannot cover is a missed notification for a request that is neither, and
  that requires a gate to open with no `Raise` *and* that request not to be the head - the same contract
  violation 3.7 already depends on, now with a slightly narrower consequence.

The loop's termination is "a start or a break", the same invariant as today: every iteration either
consumes a request or ends the walk.

### What is deliberately not changed

- `_queue` stays a `List` and `IndexFor` stays a linear scan. Insertion is once per request; the scan this
  stage removes is the one that ran per *start*.
- `ComesBefore` keeps its meaning (priority desc, then `Sequence`). It becomes the comparer's body rather
  than a predicate applied to pairs in a loop.
- `Walk()` is still the coalescing point; the index changes what a walk reads, not when walks happen.
  Coalescing them per notification is the next stage and lands independently.
- Nothing about cancellation, threading or the public surface moves.

### Tests, and the failure each one pins

| Test | Pins |
|---|---|
| A closed gate keeps its request out of the index; opening it starts exactly that request | the notification path admits the right request |
| A gate that opens with no notification still starts when its request is the head | the fallback |
| A gate that opens with no notification, and the request is not the head, starts at the next walk | the documented limit, asserted rather than hoped |
| An entry that went stale (gate closed after notification) is dropped and the next startable request starts | re-read before start |
| Requests at three priorities, one closed gate at the top, start in priority order then submission order | 3.6 within the startable set |
| A re-prioritised request that is already queued keeps its submission order at its new priority | the key is not silently re-stamped on a live entry |
| A started request is absent from both structures; a cancelled queued request is absent from both | derived state does not leak |

Each runs against `FakeAssetLoader`, which completes and rejects synchronously - so the tests can assert
effects immediately after `LoadAsync` with no await, as the existing ordering and gate tests do.

### Size and risk

~200 lines of source and ~250 of test, all inside `AssetLoadManager.cs` and `AssetLoadRequest.cs` plus
one test file. The risk is entirely in the derived state: a request that leaks into `_startable` after it
has finished would be started twice or started after its caller gave up. That is why the table above
enumerates every mutation rather than describing the idea, and why the last test checks absence rather
than presence.

### Where this sits relative to the dispatcher

This stage does not move work off the UI thread - the ~90 ms of walks becomes ~1 ms of reads, on the same
thread. The dispatcher does move it. So the order is a real choice, and the staging table's order is the
recommendation:

- **Index first** shrinks what the dispatcher later has to move, and its `~90 ms -> ~1 ms` is directly
  measurable in the harness today with no thread-shaped risk.
- **Dispatcher first** would make the index a latency fix rather than a responsiveness fix, and it is the
  stage that carries the deadlock risk (3.12's UI-thread affinity), so doing it while the walk is still
  expensive means more work under the riskier change.

Neither stage alone removes the debugger's cost, which is stage 4; the index is worth doing first because
it is the only stage whose effect is measurable without reproducing the debugger.

## Risks

Ordered by how likely each is to sink the work rather than by how alarming it sounds.

1. **The dispatcher introduces a thread the application did not have, and something will assume the
   old thread.** `EnsureUiThread` currently fails loudly, which is the right shape; a manager thread
   means every caller that relied on inline completion (a test, a helper, the demo) can deadlock if it
   waits on the returned task from a thread the manager needs. Mitigations: the dispatcher is a real
   message loop with no synchronous waits of its own, `LoadAsync` never blocks on the post, and the
   suite runs with a caller that awaits from the test thread and from the UI thread. **This is the risk
   I would put money on.**
2. **Coalescing changes start order in a way a test notices.** It should not - coalescing merges walks,
   not decisions, and the merged walk sees the same queue state the last of the individual walks would
   have - but two triggers in one turn can now produce one walk where there were two, and any test that
   asserted "this notification started this request synchronously" will see it a turn later. Mitigation:
   the tests that assert start order through `WaitForCountAsync` already tolerate that; the ones that
   assert on the synchronous return of a limit change do not, and are the ones to convert.
3. **A queued request that is abandoned still has to answer its caller.** Removing it from the queue is
   about not starting work; it does not by itself remove the exception, because a caller that awaited
   the task must still observe cancellation. So the exception reduction in stage 4 comes from the
   *control integration* no longer awaiting a cancellable task, not from the queue operation - and a
   queue removal that forgets to answer its caller is a hang rather than a saving. Mitigation: the
   removal path is asserted to complete the caller's task as cancelled, and the integration's new
   subscription path is asserted to receive that cancellation without an exception escaping.
4. **Stage 2's index is derived state, and a missed notification is silent.** A stale entry costs one
   read and is fine; a gate that opens with no notification is covered only when the request is the head
   of the queue. Anything else waits until the next walk for an unrelated reason. Mitigation: the head
   fallback, a test that opens a gate without raising and asserts the head still starts, and a test that
   asserts the documented limit rather than leaving it to be discovered.
5. **The measured hang is debugger-specific and someone concludes the work was unnecessary.** The
   ~15,600 walks and ~90 ms are present with no debugger attached; the 5-13 s frame is what a debugger
   makes of a few hundred exceptions. Both are stated separately in this document on purpose.

## Open

1. **Which thread the dispatcher gets.** A dedicated `Thread` costs a thread per application; a strictly
   serialized loop over the pool costs a hop per operation and risks pool starvation interacting with
   the decoders (which block a pool thread per image body read - measured, and left alone here). Leaning
   towards a dedicated thread with an idle timeout, but not decided.
2. **What the real debugger costs.** 5 ms per first-chance event reproduced the symptom; an actual
   measurement of Visual Studio's per-event cost would turn the estimate into a number, and is the
   single cheapest thing to do before stage 4 is scoped.
3. **Whether 202 images for one channel view is the workload to design for.** It is the application's
   shape today (a user list plus one hover card per message). A user list that only created image
   controls for rows in view would be 30, not 202, which would make stages 1-2 much less urgent and
   stage 4's cancellation count much smaller. That is an application-side fix and it is out of scope
   here, but it is the honest context for these numbers.

## What this must not preclude

- **A cache of completed results above the decoder**, which is `ASSET-TRANSPORT-SPLIT-PLAN.md` D7's own
  open question 3 and the answer to D7's duplicate-request cost. It is struck from this plan because it
  is a different problem from the hang and was not asked for - not because it is a bad idea. If it is
  built later, `ImageData`'s ownership of its source is what it has to change, since `ImageData` carries
  per-view playback state and disposing one would take the pixels from every other view over it.
- **A transport-decorator cache** (`ASSET-TRANSPORT-SPLIT-PLAN.md`, open question 3), the body-level
  version of the same idea at a different layer.
- **Coalescing identical in-flight requests**, if a cache ever turns out not to cover a case.
- **A queue that is not FIFO within a priority** for some future consumer, if a priority signal better
  than in-view/background appears.
- **Removing the manager thread** in favour of a fully concurrent design, if the contention ever
  justifies it. Nothing in M1 assumes the thread is permanent, only that the state is confined.

## Related work parked

The transport's send was moved off the UI thread in `0.0.2-test.56` (PR #293): `DownloadAsync` is
entered on the caller's thread, so its synchronous prologue - client creation, request construction, and
`SendAsync` with the proxy resolution that precedes its first await - now runs inside a `Task.Run`.
Measured before that change, across 1,032 real avatar fetches: median 0.05 ms, p95 0.10 ms, worst
1.5 ms per fetch. Small on average, unbounded in principle, and it was work on the paint thread that
nothing in the design required.

It is parked rather than built on, for two reasons. It is **not** the fix for the hang in this document,
which is exception-shaped and unaffected by where the send begins. And it becomes redundant once the
manager has its own thread (stage 3), because a send started from the manager's thread is already off the
UI thread: if stage 3 lands, one of these two mechanisms goes, and the plan is deliberately not
prejudging which. Nothing here depends on the `Task.Run` staying.
