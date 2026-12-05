# Frame requests

Status: **built.** The contract in section 2, the scheduler change in section 5 and all three
implementations from section 3 - GTK4's, AppKit's and Win32's - exist in the tree.
Everything below is still the design those layers are held to, and where reality contradicted it the
correction is recorded beside the decision that made it. The facts the design rests on do exist, and
each carries the `file:line` that was read to establish it against `develop` at `5788…`; a reference
whose file has moved since the design was written is corrected rather than left to drift.

This is the clock the animation scheduler has been missing. `AnimationScheduler` used to tick from a
fixed 60 Hz timer, and its own remark said so, along with the reason it did not use the display's
rate. The implementation retired that sentence (D16): `DefaultFrameInterval` now documents itself as
the fallback timer's default (`AnimationScheduler.cs:104-107`):

> How often the fallback clock ticks: sixty a second, which is a frame per screen refresh on the
> displays most applications run on and is smooth enough that a short animation does not visibly
> step.

The old remark made two claims. The first - that no backend reports the rate - is no longer true:
all three backends report `Screen.RefreshRate`
(`Screen.cs:47`, filled from `Gtk4ApplicationBackend.cs:580-586`, `AppKitApplicationBackend.cs:674`
and `NativeMethods.cs:1252-1260`), and two controls already read it (`BusyIndicator.cs:270`,
`ProgressBar.cs:340`). The second - that a timer cannot honour a rate it was not designed for - is
the real reason a timer cannot do this job, and it is exactly what a platform frame callback fixes:
the platform does not have to honour an interval we chose, because it tells us when a frame is.

Paths are relative to `src/`: `Application/`, `Controls/`, `Core/`, `Hooks/`, `Platform/`, `Services/`
and bare file names such as `UiHost.cs` are all under `core/Kolvir/`; `common/` is
`features/Kolvir.Feature.Animations/common/`; and the backend directories
(`Kolvir.Backend.AppKit/` and the rest) are named in full.

## 0. Premises

Given by the request, not argued here:

1. **The service is per window.** A window-scoped DI service that invokes a registered handler once
   per frame.
2. **Per display where the platform allows it, per desktop where it does not.** A window's frames
   should follow the display the window is on; a platform that cannot say which display gets the
   desktop's rate instead, and that is acceptable.
3. **Only real frames.** In spirit like `window.requestAnimationFrame`: a window that is not
   visible - minimised, occluded - produces no calls, and a frame that will not be shown is not
   delivered.
4. **Each backend provides its own implementation**, registered when the DI container is built.
5. **Lazy attachment.** The native facility is hooked up only while some application code has a
   handler registered.

The names are ours. Premise 1 fixes the shape of the surface, not its spelling.

Two design facts about the feature this feeds into, stated as design rather than as history:

- `AddAnimations()` is the opt-in. It registers the scheduler and the default
  `ScrollAnimationOptions` - a 200 ms duration on the `EaseOutCubic` the record already defaults to -
  and `ScrollAnimationDefaults.Options` is how an application replaces them.
- An application that never calls `AddAnimations()` has no scheduler and no defaults, so nothing
  animates and every scroll is instant.

## 1. What is there today

Verified in this tree; the decisions below rest on these.

- **Per-window service scopes already exist.** `Window` creates one in its constructor
  (`Application/Window.cs:77`), exposes it as `Services` (`:178`), and fills a `WindowAccessor`
  inside it so that a factory can receive the window. `AddWindowScoped<TService>` is the helper for
  precisely this shape (`Services/WindowScope.cs:32`): "created once per window, receives that
  window, and is disposed when the window closes". Registration is lazy, so a window that never
  resolves a service pays nothing for it.
- **A backend already contributes registrations.** `IApplicationBackend.RegisterServices`
  (`Platform/IApplicationBackend.cs:115`) is called from `Application.cs:110`, before the
  application's own `ConfigureServices` runs, so an application can override anything a backend
  registers. The headless backend registers a dialog service and nothing else
  (`Kolvir.Backend.Headless/HeadlessApplicationBackend.cs:134-139`).
- **Visibility has a public form.** `WindowState.Minimized` (`Application/WindowState.cs:13`),
  reached through `Window.State` (`:319`) and the backend's `IWindowBackend.State`
  (`Platform/IWindowBackend.cs:157`), with `AddStateChangedHandler` (`:424`) to hear about changes.
  GTK4 polls it rather than being told: "minimize is polled because GTK does not notify on it"
  (`Kolvir.Backend.Gtk4/Gtk4WindowBackend.cs:376-378`).
- **There is no hide.** `WindowPhase.Hiding` and `WindowPhase.Hidden` are declared and raised by
  nothing (`Hooks/WindowPhase.cs`), because `Window` has neither a `Visible` property nor a `Hide`
  method. "Hidden" is not a state this library can currently produce, and the design below is
  written for the states that exist.
- **The consumer already has a seam.** `AnimationScheduler` takes an `IAnimationFrameSource`
  (`common/AnimationScheduler.cs:94`), whose contract is `Start(TimeSpan, Action)` /
  `Stop()` (`common/IAnimationFrameSource.cs:30`, `:33`). Production uses
  `AnimationTimerFrameSource` (`common/AnimationTimerFrameSource.cs:21`), which is a `Timer` asking
  the backend for the wait; tests supply their own and fire `Tick` by hand.
- **Time is wall-clock, not frames.** `AnimationSet` measures against
  `scheduler.Time.GetTimestamp()` and `GetElapsedTime` (`common/AnimationSet.cs:254`, `:350`,
  `:385`, `:443`). `SMOOTH-SCROLLING.md` §11 records why that matters: on a 50 Hz host a 200 ms
  glide took **198.6 ms**, because the timeline is time and not tick count.
- **A control can name its window.** `Control.Host` (`Core/Control.cs:938`) and `Control.Window`
  (`:955`), and `UiHost.Services` is the window's provider (`UiHost.cs:413`).
- **The scheduler is found through the application**, not through a control:
  `AnimationScheduler.FindRegistered()` reads `Application.Current.Services`
  (`common/AnimationScheduler.cs:200-201`), and the scroll feature asks it twice
  (`common/ScrollAnimationState.cs:112`, `:222`).
- **Every backend presents on demand, not continuously.** GTK4 queues a render on the GL area or a
  draw on the picture, from wherever a frame was asked for (`Gtk4SkiaView.cs:317`, `:714`, `:888`)
  and from `QueueRepaint` (`:1555-1565`). AppKit paints in `UpdateLayer` because the view is
  `WantsUpdateLayer` (`AppKitSkiaView.cs:352`, `:354`), and the Metal half says what the frame's
  timing is: "The commit is what vsyncs the frame" (`AppKitMetalSurface.cs:620`). Win32 paints in
  `WM_PAINT` → `OnPaint` (`Win32WindowBackend.cs:1971`, `:2213`), and its GL surface asks the driver
  for a vsynced swap (`Win32GlSurface.cs:521`) whose present is `wglSwapBuffers` (`:565`); its
  Direct3D 12 tier is instead paced by a swap-chain frame-latency waitable with a 2 ms timeout
  (`Win32D3D12Surface.cs:1840`, `:1498`).
- **No backend uses a platform frame facility today.** A search of `src/` for `FrameClock`,
  `AddTickCallback`, `DisplayLink`, `CVDisplayLink`, `DwmFlush`, `D3DKMT` and `OcclusionState`
  finds nothing. Everything below is new, and nothing below is a change of behaviour that already
  exists.

## 2. The contract

**D1. The service is `IFrameRequestManager`: a public interface in `Kolvir`, resolved from a
window's scope, and optional.** Concretely:

```csharp
namespace Kolvir;

/// <summary>Asks the window's display for a callback before each frame it is going to show.</summary>
public interface IFrameRequestManager
{
    FrameRequest AddFrameRequestedHandler(Action handler);
    void RemoveFrameRequestedHandler(FrameRequest request);
}

/// <summary>One registration. Disposing it is the same as passing it to Remove.</summary>
public readonly struct FrameRequest : IDisposable
{
    public bool IsPending { get; }
    public void Dispose();
}
```

The name accepts the request's own offer. `IFrameClock` was the alternative and is worse: the clock
belongs to the display, and this object is the window's *permission to ask it* for something.
`IFrameRequestService` matches `IDialogService` in spelling and says nothing more. "Manager" is
vague and it is the word the user reached for.

**D2. It lives in core and is unregistered by default, because a backend cannot reference a
feature.** The premise says each backend supplies the implementation when the container is built,
and backends reference only `Kolvir`. So the interface, the token and nothing else go in core; the
three implementations live with their backends. The headless backend registers **nothing**, which is
the one place this differs from `IDialogService`: dialogs are part of v1 and every backend must
provide one, while a headless backend has no frames and a no-op implementation would be a lie that
costs an object per window. Absence is the signal, so the consumer uses `GetService` and falls back
(§6).

**The token is constructed only by the manager that owns the registration.** `FrameRequest`'s
constructor and the registration bookkeeping are `internal`, because a token an application could
build would be a token naming nothing, and the public surface then stays the interface and the
token's two members. The backends reach the constructor as friends, the way this repository already
lets a backend see an internal: `src/core/Kolvir/Kolvir.csproj` grants `InternalsVisibleTo` for the
Win32 backend (the HDR switch), and the same group now names the GTK4 and AppKit backends.

**D3. The pairing is `Add…Handler` / `Remove…Handler`, but `Remove` takes the token rather than the
handler - a deliberate departure from `FEATURE-COST-POLICY.md` §5.4.** The policy's reason for
handler-taking pairs is that an event has no other identity. This is not an event: two registrations
of the same delegate are legal (a `static` method, a shared lambda), and no handler-taking `Remove`
can tell them apart. The token can, and it is an 8-byte struct - one reference to the registration it
names, which carries the registration's id and the manager that owns it - so `using var request = ...`
allocates nothing. `AddLocationChangedHandler` (`IWindowBackend.cs:412`) and `Window.AddShownHandler`
(`Application/Window.cs:598`) already return `IDisposable` for the same convenience; the token is
that object without the object.

Because the token is a value, its edges have to be defined rather than left to whoever implements it
first. **Removal is idempotent**: disposing a token twice, or disposing one that has already been
passed to `RemoveFrameRequestedHandler`, does nothing the second time. `IsPending` reads `false` after
removal, `false` once the window's manager has been disposed, and `false` on `default(FrameRequest)` -
which is itself a legal token to remove and does nothing. **A token whose manager is gone is a no-op
and never a throw:** a handler that disposes late is an ordinary race between a frame and a window
closing, not a mistake by the caller, and throwing from inside a frame callback would turn that race
into a faulted application. Copies of the struct are safe for the same reason - a copy carries the
registration's identity, not a second registration, so two copies both name one entry and whichever
removes first is the one that removes it. That is precisely why the token carries an id and not just
the delegate, and it is what makes `using` around a value type correct rather than a trap.

**D4. A registration is continuous until its token is disposed. There is no one-shot form.** The
alternative is rAF's default - the handler is dropped before it runs, and endures only if it
re-registers - and it is the wrong default here twice over. rAF's rule exists to bound the cost of a
forgotten registration in a language where the registration is the only handle the caller holds;
here the token is the handle, and a caller that wants one shot disposes from inside the handler in
one line. And every consumer in the tree wants every frame until it stops - an `AnimationSet` until
it finishes, the marquee bar and the busy spinner until they are hidden - so a one-shot contract
would make them re-register per frame, which is one allocation per frame in the bookkeeping - the
precise thing §8 exists to forbid.

**D5. A handler receives nothing.** No timestamp, no frame number, no predicted presentation time.
The reasoning is the one §1 already establishes: `AnimationSet` must measure wall-clock, because a
duration counted in frames makes the animation's *speed* depend on delivery (and `SMOOTH-SCROLLING.md`
§11's 198.6 ms measurement is what that looks like when it works). A frame timestamp would be a
second way to measure the same thing, and the tempting one - a consumer that measures against frames
is exactly the drift the wall clock removes. rAF passes a timestamp because JavaScript has no other
cheap monotonic clock; C# does, and this feature already depends on a `TimeProvider`.

The alternative - a `FrameInfo` struct carrying the frame's start time from the application's
`TimeProvider` - is deferred rather than dismissed, and §11 records why: the momentum and velocity
work `SMOOTH-SCROLLING.md` §12 defers would want it, and there is nothing to build it against yet.

**D6. Handlers run in registration order, on the UI thread, and one handler that throws does not
stop the rest of the frame.** Order is registration order and nothing else; no priorities, no
phases. A priority parameter (GTK has one; rAF has none) is a second ordering rule to learn for a
consumer that is a list of animations. The thread is the UI thread for every member of the interface
and for every handler, so a handler may touch controls directly - which is what
`AnimationTimerFrameSource` already arranges through `Application.BeginInvoke`
(`common/AnimationTimerFrameSource.cs`, and `Application.cs:572` for the call).

The throw rule is per handler, each invocation wrapped so that an exception reaches
`Application.HandleNativeBoundary` (`Application.cs:811`) - the codebase's answer to anything that
would otherwise unwind into a native frame, and what the model's own `Guard`
(`Application.cs:841`) does. The reason it is per handler rather than once around the frame: an
application whose unhandled-exception handler returns `true` keeps running, and a single frame-wide
guard would then leave every *other* animation frozen forever behind the one that throws. Per-handler
isolation costs one `try` per handler per frame and keeps the failure local to the handler that
caused it. A throwing handler stays registered - silently unregistering it would make a bug look
like a feature that stopped working - so it throws again next frame, which is loud and diagnosable,
which is the point.

One more rule the dispatch keeps, because a backend's own callback is what asks for it: **a frame
that arrives while a frame is being dispatched is the same frame and is dropped.** A handler that
opens a modal dialog hands control to a nested loop - GTK's and AppKit's both run the frame source
from inside it - and delivering the handlers again there would advance every registration twice for
something the display showed once. The guard lives in the shared half (§4), so no backend has to
remember it.

**D20. `ForceTick` dispatches the handlers once, on the calling thread, and does not un-gate the
clock.** Premise 3's gate is the design: a window that is minimised, cloaked or occluded is delivered
no frames, which is what §10 records a minimised window doing - zero, and nothing raised while it is
down. The consequence is that a process with no visible window does not tick at all, so an automated
test can render the current state - a paint into a bitmap needs nothing from the clock - but cannot
make the animation *progress*. `ForceTick` closes that hole without weakening the gate:

- **It is a dispatch on top of the clock, not a second clock.** The one method on
  `IFrameRequestManager` runs the shared half's walk once, now, on the thread that called it. Nothing
  in a backend is consulted, re-armed, paused or reset: the tick callback stays attached, the display
  link keeps its `Paused` state, and `Win32FrameDelivery`'s pending flag is neither set nor cleared.
  A frame already queued for the UI thread is still delivered, and the next compositor pass queues
  one more - so a forced tick and a real tick each deliver exactly once, in whichever order they
  arrive. An application that never calls it runs exactly the code it ran before it existed, which is
  the property that makes this safe to add to a shipped contract.
- **The caller must own the UI thread, and one that does not gets an exception rather than a
  foreign-thread dispatch.** Handlers are documented to run on the UI thread and a handler may touch
  controls (D6), so dispatching them anywhere else would break a guarantee the caller has no way to
  see broken. The check is `Application.CheckAccess` (`Application.cs:545`) - the definition every
  other thread check in the library uses - and the exception names the rule and the fix: marshal with
  `Application.Invoke` or `Application.BeginInvoke`, then force the tick from the work that runs
  there. A process with no `Application` at all has no UI thread to own, so it throws as well rather
  than trusting whoever holds a hand-built window scope: the Win32 manager already refuses to post a
  frame in that state (`Post`, `Win32FrameRequestManager.cs`), and this is the same answer.
- **A forced tick from inside a dispatch throws; it does not recurse.** A frame that arrives while
  one is being dispatched is dropped, because two announcements of one displayed frame are one frame
  (D6). A caller who asks twice, or from inside its own handler, has made a mistake instead - asking
  for a tick from a handler would run every registration twice for one call - so it is an exception
  naming the rule. The guard is the same `_dispatching` flag, read rather than ignored.
- **The advancement is real time, and a jump is correct.** A handler measures the gap itself with a
  `TimeProvider` (D5, and the seam `BusyIndicator` and `ProgressBar` already take for their floors), so
  a forced tick five minutes after the last one advances the animation by five minutes. That is the
  right answer and not a defect: the state becomes consistent with the clock, and one forced tick is
  never worth one frame interval. The alternative - advancing by the last interval or by a nominal
  16.7 ms - would put the animation deliberately out of step with the time that actually passed,
  which is the drift `SMOOTH-SCROLLING.md` §11 measured this timeline to avoid.
- **No handlers is a no-op, and no manager is still the caller's problem.** A manager with nothing
  registered returns without touching the facility, attaches nothing and allocates nothing. A window
  whose scope has no `IFrameRequestManager` - the headless backend, a backend that declined, a window
  that never had one - stays the absence §6 already describes: it is the caller's to handle, and the
  one method added here does not change what absence means.
- **What it is not.** It does not advance a *virtual* clock. Deterministic frame intervals with no
  real elapsed time - a test that wants "one frame" to mean exactly 16.666 ms whatever the wall clock
  did - need a settable `TimeProvider` plumbed through the animation path, which is a feature of its
  own (§11) rather than something this method half-provides.

The cost is what D19's table implies for one more member: a method on an interface every backend
already implements, one call into the shared walk per invocation, no allocation and no retained
state - the three implementations are one line each because the rule lives in the shared half (§4).

## 3. What "once per frame" means, platform by platform

One rule first, because it constrains all three implementations.

**D7. A frame callback never runs inside a paint.** Both backends that have a paint loop already
treat "something invalidated while drawing" as a hazard and defer it: AppKit bounds the deferred
repaint and says so when it gives up (`AppKitSkiaView.cs:381-392`), and GTK4 routes a repaint asked
for from inside a frame through `IdleAdd` (`Gtk4SkiaView.cs:1524-1536`). A frame callback that ran
*inside* the paint would be inside that state on every frame. So the callback runs before the paint
begins - on the main loop, not in the paint - and a handler that invalidates is asking for the frame
that is about to be drawn, which is exactly rAF's ordering.

### GTK4

**D8. GTK4 uses `Gtk.Widget.AddTickCallback` on the window's drawing widget, and neither the rate nor
the visibility is the manager's to decide - both are whatever the platform's clock gives it.** The
pinned binding (GirCore 0.8.1) exposes `AddTickCallback(TickCallback)` and
`RemoveTickCallback(uint)` on `Gtk.Widget`, with
`TickCallback` being `bool (Gtk.Widget, Gdk.FrameClock)`; `Gtk.Widget` also has `GetFrameClock()`,
`GetMapped()`, `GetRealized()` and `IsVisible()`. This was read out of the package the project pins
(`GirCore.Gtk-4.0` 0.8.1), not out of documentation.

GTK's own documentation for `gtk_widget_add_tick_callback` says the callback runs before each frame
and that returning `FALSE` removes it, and the `GdkFrameClock` documentation says the clock is
throttled to the display's refresh rate. Those two together were the whole argument, and the hardware
pass qualified both halves of it. What GTK is throttled to is the compositor's presentation clock, and
there is one only when something is compositing. Where there is - `linux2`, GNOME on Wayland - the tick
kept the panel's rate whether the handler painted or not, within 0.6 %: 16.765, 16.701 and 16.678 ms
painted against 16.670 ms of presentation feedback, 16.667 ms idle, and a GTK4 control with no Kolvir
in it agreeing with the manager within 0.4 % in both states. It followed the rate the renderer could
actually sustain rather than free-running, and `GDK_DEBUG=frames` reported the true interval. Where
there is not - `linux`, GNOME on X11 with no compositor - GDK reported the display's interval correctly,
as 20.0 ms, and paced from its own fallback timer at about 5 ms anyway: 91 to 105 Hz with a frame
painted per tick and 168 to 203 Hz with nothing painted, on a display whose only mode is 50 Hz,
reproduced by a GTK4 probe that contains no Kolvir at all. So the rate claim above was **measured
false in one supported configuration**, and what fails there is the platform honouring the interval
rather than our reading of it - the rate is never read at all (D13) and there is no interval anywhere
in `Gtk4FrameRequestManager`, which is exactly why the X11 numbers are GDK's timer.

The visibility claim needed the same treatment, and it is not one answer: **it is right for a window
that is painting and wrong for one that is idle.** The suspension is the buffer commit - a frame the
compositor was asked for and has not released - and not the clock knowing the window is hidden. A
window whose handler invalidated every frame stopped ticking at the minimise and resumed at the
restore; the same gesture on a window whose handler painted nothing left the ticks running at a flat
60 Hz while a screenshot confirmed the window was gone. For the case the design exists for - an
animation is running, so every tick is painted - the claim holds and was verified on both hosts. §10
has the numbers and the conditions they were taken under.

Two things follow, and the second is where the measurements went.

- **Stopping is two mechanisms, and both are needed.** Returning `false` from the tick removes it;
  `RemoveTickCallback` removes it immediately. The manager does both: `Remove` drops the id and
  clears its handler list, and the callback also returns `false` when it finds the list empty, which
  covers a removal that lands between the tick being scheduled and the tick arriving.
- **What the hardware pass found, and did not.** That a minimised window stops ticking is true on
  X11 (three ticks in five seconds through a WM minimise, resuming on restore with the registration
  intact) and true on Wayland when it is painting (three seconds of nothing in a twenty-four second
  run, longest gap 3.59 s) - and false on Wayland when it is not (§10). That a frame is painted for
  every tick was confirmed: 914 ticks to 914 paints on X11, one paint per tick on every Wayland run.
  What it did not establish is the move: neither host has a second display at another rate, so a
  window dragged to a 144 Hz monitor is unmeasured on GTK4, and the claim that it would follow is the
  same mechanism as above rather than a result. Nor is a tick per paint a proof that the callback
  runs before the paint - it is what the ordering predicts and what was seen, and the ordering itself
  is still read out of GTK rather than measured.

The throttling GTK does internally is `Gdk.FrameTimings`, which reports the interval the clock believes
it has: `GetCurrentTimings().GetRefreshInterval()` reads **0** in every sample on Wayland GDK 4.22, in
this manager and in a control with no Kolvir in it, and `GetFps()` reads 0.0 beside it. The field that
is populated there is `GetPredictedPresentationTime()`, advancing 16663.7 to 16765 µs a frame, with
`GetFrameCounter()` incrementing once per tick. It is still free in the sense that matters - not code
we write, test or get wrong - and it is also, on that display server, the number that is missing.

The widget the tick is attached to is the drawing area, which is the transparent input area the view
keeps on top of whichever surface is presenting (`Gtk4SkiaView.cs:404` and the repaint it
shares, `:1555-1565`). In the CPU tier that area is also the widget whose draw function paints the
frame. In the GL tier the painting moves to the `Gtk.GLArea`, and the tick stays where it is: all
three children - area, picture, GL area - hang off the one toplevel, so they have the one
`GdkFrameClock`, which is the window's. The area is the one that is mapped in both tiers - the
picture and the GL area trade visibility with the seam - so "the widget's clock" is the window's
frames by construction rather than by which tier happens to be live.

### AppKit

**D9. AppKit uses `NSView.GetDisplayLink(target, selector)` and `NSWindow.OcclusionState`;
`CVDisplayLink` is not used.**

The binding targets `net10.0-macos` with `SupportedOSPlatformVersion` 14.0, and
`NSView.GetDisplayLink(NSObject, Selector)` - `-[NSView displayLinkWithTarget:selector:]` - is
present in the macOS 26 reference assembly the target framework compiles against, returning a
`CoreAnimation.CADisplayLink` with `AddToRunLoop(NSRunLoop, NSRunLoopMode)`, `Paused`,
`Invalidate()`, `PreferredFrameRateRange` and `TargetTimestamp`. Apple's documentation says the
display link belongs to the view, and that is why it ships: **it is per display by construction**,
because it is the display the view is on that drives it, and a window dragged to another monitor
follows that monitor with no code from us. That is premise 2 satisfied without a mixed-rate problem
to argue about.

`CVDisplayLink` was the alternative and loses on three counts. Apple deprecated it (macOS 15 - a
documentation fact, not one this tree can show: the binding at this version carries no
`[ObsoleteAttribute]` on `CoreVideo.CVDisplayLink`, so nothing would warn). It calls back on a
thread of its own, which means the frame has to be marshalled to the main thread before any handler
can touch a control, which is the one hop GTK and AppKit's own display link do not need. And it is
attached to a display, not to a view, so the window-to-display mapping is ours to maintain and to
fix when the window moves. The modern API is strictly less work.

Visibility is `NSWindow.OcclusionState` rather than `WindowState.Minimized`, because occlusion is
what AppKit can answer and what actually stops the frames: a window that is fully covered by another
application is occluded, produces no frames, and needs none. `Paused` on the display link is how the
manager stops it. Note the caveats honestly: Apple documents the occlusion state as a hint and says
it is not updated instantly, so a frame or two may arrive after the window is covered - which is
harmless, because a handler that runs is a handler that produced a value nobody saw.

As built (layer 4), read out of the pinned reference assembly rather than memory: the binding exposes
`NSView.GetDisplayLink(NSObject, Selector)` returning `CoreAnimation.CADisplayLink`, with
`AddToRunLoop(NSRunLoop, NSRunLoopMode)`, `Paused`, `Invalidate()` and `PreferredFrameRateRange`;
`NSWindow.OcclusionState` (`NSWindowOcclusionState.Visible` is 2), `NSWindow.IsVisible` and
`NSWindow.IsMiniaturized`. The one shape it does not expose is
`NSWindowDidChangeOcclusionStateNotification` - there is no constant on `NSWindow` for it - so the
manager registers that notification by AppKit's own name string. The miniaturise and deminiaturise
constants are exposed and used normally. The gate is occlusion **and** `IsVisible` **and** not
`IsMiniaturized`: a minimised window is checked explicitly rather than assumed to be occluded, which
is the conservative reading of D13. `PreferredFrameRateRange` is left unset, so the link runs at the
display's default and the rate is still never read. The link is added to the main run loop in the
common modes, and the callback still checks `NSThread.IsMain`: on the main thread the handlers run
directly before the paint, and off it the frame is marshalled with `BeginInvokeOnMainThread` under a
single-pending flag, so D6's UI-thread guarantee does not depend on a delivery thread this host
cannot exercise.

What the hardware pass must confirm: that the selector is delivered on the main thread; that setting
`Paused` stops delivery promptly rather than after one more callback; that a minimised window
(`NSWindow.IsMiniaturized`) delivers nothing; and `PreferredFrameRateRange` on a ProMotion panel,
where the display link may legitimately choose less than 120 Hz for content that is not moving
quickly.

### Win32

This is the platform that has to take premise 2's "per desktop is acceptable".

**D10. Win32 takes `DwmFlush` on one application-wide worker thread, marshalled to the UI thread,
with `IsIconic` and DWM cloaking as the visibility gate.** The three candidates and what each is:

- **`DwmFlush`** (`dwmapi.h`, documented as flushing the composition queue and waiting for the DWM to
  complete composition). It is asynchronous with respect to *this window's* output and waits on the
  desktop's composition pass, so it is the per-desktop option by definition. It is documented, it is
  supported, it needs no device and no adapter handle, and it works the same whatever present tier a
  window fell back to.
- **`D3DKMTWaitForVerticalBlankEvent`** (declared in `d3dkmthk.h`, and present on this machine -
  see §10) waits on a specific adapter's VidPn source, so it *is* per display, which is premise 2's
  preference. It was opened and driven here and paced at the same interval as `DwmFlush`. It is not
  chosen: `d3dkmthk.h` is the header the D3D runtime and display drivers share, and Microsoft does
  not document it as an application contract. A shipping clock whose failure mode is "an escape
  struct grew a field in the next Windows build" is not a clock this library should own. Named,
  measured, deferred (§11) - and it is the upgrade path for a mixed-rate desktop.
- **Driving the callback from the existing present path.** The GL tier really does block on vsync -
  `swapInterval(1)` is set when the extension is present (`Win32GlSurface.cs:516-521`) and the
  present is `wglSwapBuffers` (`:565`) - so a callback run immediately after the swap would be
  perfectly placed, per window and per display, with no new wait at all. It is rejected as a *clock*
  because it would run at three different rates depending on which tier a window landed on: the
  Direct3D 12 tier is paced by a frame-latency waitable that is waited on with a 2 ms timeout
  (`Win32D3D12Surface.cs:1840`, `:1498`), and the GDI fallback has no vsync at all. A clock whose rate
  is a property of the renderer is not a clock. It is kept as the *sanity check*: the manager's
  cadence should agree with the present path's, and a disagreement is the first thing to look at when
  a frame looks late.

The cost of the choice, concretely: **one thread** for the whole application while any window has a
handler (not one per window, because the wait is desktop-wide), one blocking kernel wait per frame
off the UI thread, one `BeginInvoke` per frame with a single-pending flag so that a busy UI thread
queues one frame and not four, and no allocation in the manager's own bookkeeping - the gate, the
single-pending flag, the queued callback and the wait allocate nothing. What a frame does allocate
is the marshal: one delegate dispatch's worth, measured at **127 bytes per frame** on this box
(§10). The thread is created by the first registration anywhere in the application and joined - not
idled - when the last one is released, because a thread is the largest thing here.

Failure modes, each with its answer:

| Failure | What happens | Answer |
| --- | --- | --- |
| Composition is off (`DwmIsCompositionEnabled` false) | `DwmFlush` returns immediately and the loop would free-run | Fall back to the timer for the whole application (§6). Measured on here: composition is on. |
| A busy UI thread | Frames wait behind the work that is late | One pending frame is coalesced; frames are missed, never accumulated, which is what rAF does. |
| A slow handler | The pending flag stays set until the UI thread takes the frame, so the rate falls to what the handler can sustain | Correct: a frame the machine cannot draw is not a frame. The alternative - running the handler on the worker - is rejected outright; handlers touch controls. **Corrected (D10's wait removed):** the thread used to wait for the delivery, which made the rate the handler could sustain round *up* to the next composition pass. At 60-120 Hz that rounding is invisible; at 240 Hz (4.17 ms a pass) a paint a little over one pass lands alternately on one pass and two, and the picture stutters at half the panel's rate instead of running smoothly at a lower one. The flag keeps the row's promise without the quantisation. Reported against the stack top on a 240 Hz machine as "rapid wheel scrolling drops frames"; the pre-stack timer delivered every ~16.7 ms and never overran a pass, which is why `develop` looked smooth. |
| Moving the window to another monitor of a different rate | Nothing; the compositor's rate applies to every window | Accepted by premise 2, and the single-display host this was measured on cannot distinguish the two (§10). |
| A window that is cloaked (another virtual desktop) | Windows does not paint it | `DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, …)` is checked in the same gate as `IsIconic`; the call is already declared (`NativeMethods.cs:1473`) and wrapped for colour attributes at `:1437`. |
| Recreating the native window | The handle the gate reads is gone | Everything re-registers at `WindowPhase.NativeWindowRecreated`, the phase that exists for exactly this (`Hooks/WindowPhase.cs`); the Win32 backend already raises it and its own remark says "everything bound to the old handle lets go". |

The busy-UI-thread row is about coalescing and not about cost: the frame that is queued still pays
the marshal - 7,344 bytes across 58 frames in five seconds, against 0 for the same loop with no
manager (§10) - and a frame that is dropped before it is queued pays nothing at all. Coalescing makes
the frames sparse under a slow handler; it does not make them free.

The gate itself is `IsIconic` beside `WindowState.Minimized` - the backend already tests it at
`Win32WindowBackend.cs:1110` and `:1878` - plus cloaking. Checking it per frame costs two calls and
is what makes "a minimised window stops" true rather than hoped for.

As built (layer 5), and read back out of the tree rather than assumed from the paragraphs above:

- **The facility is a thread, not a handle binding.** `Win32FrameClock` is an application-scoped
  singleton created by the first `Subscribe` and joined by the last `Subscription.Dispose`
  (`Win32FrameClock.cs`). Windows join it through `Win32FrameRequestManager`, which is registered
  window-scoped from `Win32ApplicationBackend.RegisterServices`. Nothing about the wait needs a
  window, so a registration made before the window exists attaches immediately and its frames are
  refused until the gate has one - D12's answer without D12's premise (see below).
- **The gate** is `Win32FrameGate`: one published handle and the two interop answers. The handle is
  taken from the backend on construction, republished on `Shown` and on
  `WindowPhase.NativeWindowRecreated`, and forgotten on `Closed`. The recreation is what forced one
  addition to the backend: `Win32WindowBackend.AddNativeWindowRecreatedHandler`, an internal
  sibling of the GTK4 and AppKit `AddViewCreatedHandler`, raised just before the hooks hear that
  phase (`Win32WindowBackend.cs:4516`). The manager cannot be a window hook, because
  `RunWindowHooks` resolves every `IWin32WindowHook` at every phase and that would build a manager
  for every window in the application.
- **The hop** is `Win32FrameDelivery`: one frame in flight, the gate answered before the queue and
  again before the handlers. The frame thread does **not** wait for the delivery before its next
  `DwmFlush`; the pending flag is what bounds the hop at one. The table's slow-handler row is kept by
  that flag - a slow handler leaves the flag set, so the frames it cannot draw are dropped rather
  than queued - but the rate the handlers run at is the UI thread's own rather than that rate rounded
  up to the next composition pass (D10's correction below). The reset still clears the flag, so a
  teardown leaves nothing set for the window's next life and a registration made after the last
  removal can queue a frame of its own.
- **Composition is probed once, when the container is built, and the answer is whether the service
  exists at all** - not whether it delivers. `RegisterServices` registers the manager only when
  `IsCompositionEnabled` and `IsFlushAvailable`; otherwise the window scope has no
  `IFrameRequestManager` and the scheduler's timer drives every window (§6). That is the only shape
  in which "no manager" and "manager that declined" can be the same answer, because the scheduler
  asks once, when a set starts, and keeps the answer for the set's life.
- **Composition that goes away after registration is not handled**, and the design never said what
  it should do. A `DwmFlush` that fails is not a frame, so nothing is dispatched and the loop backs
  off one 16 ms step rather than spinning; the sets keep the manager they chose. This is recorded in
  §11 rather than answered.
- **The interop is behind an internal seam**, `IWin32FrameInterop` (`IWin32FrameInterop.cs`), with
  the real `Win32FrameInterop` as its only implementation in an application. That is what makes the
  thread's lifetime, the coalescing, the gate and the decline testable with no compositor.
- **"No allocation per frame" is the manager's bookkeeping, not the marshal.** The gate, the
  single-pending flag and the queued callback allocate nothing; the one allocation a delivered frame
  makes is `Application.BeginInvoke`, which wraps the action in its own guard before queueing it.
  Measured on this box: **127 bytes a frame**, 7,344 bytes over 58 frames in five seconds, against
  **0** for a control run of the same loop with no manager (§10). That is one delegate dispatch's
  worth, it is the API's cost rather than this feature's, and the AppKit manager pays the same one on
  the frames it marshals - but it is not zero, and no manager that marshals to the UI thread can make
  it zero. The lazy-hookup and thread-lifetime claims are untouched: they are about what exists, and
  this is about what a frame costs while it does. **Amended:** the wait that used to follow the queue
  is gone (D10's correction), so the bookkeeping is now one exchange on the flag and nothing else;
  the marshal's 127 bytes are unchanged.

## 4. The lazy hookup

**D11. The native facility is reference-counted by registration: the first `AddFrameRequestedHandler`
attaches it, and the last removal or token disposal releases it before returning.** This is premise
5, stated so that it can be tested:

> With no handler registered on a window, that window holds no platform frame facility: no tick
> callback id, no display-link object, no reference to the application's frame thread. The
> application's Win32 frame thread exists only while at least one window anywhere in it has at least
> one handler. Adding a handler attaches the facility; removing the last one detaches it
> synchronously; and repeating add/remove a thousand times leaves no thread, handle or callback
> behind.

Nothing about that statement needs a display to check: it is a state machine over a count, and §9
pins it with a fake.

**D12. Attachment happens on the first registration, not on `Shown`.** An animation can start from a
`Created` handler or from a control that is not yet shown; gating on `Shown` would silently drop the
first registration's frame. Win32 does **not** have its `HWND` by `Created` either - that was the
design's third wrong premise, and layer 5's: `Win32WindowBackend` builds the native window lazily in
`EnsureCreated`, on the first `Show` (`Win32WindowBackend.cs:1501`, `:1545`), which is later than the
model's `Created` phase. It does not need one. The facility is a thread and a wait, neither of which
belongs to a window, so the first registration attaches it there and then, and the gate holds
whatever handle the platform currently reports - zero until the window exists, published again on
`Shown`, and replaced at `NativeWindowRecreated`. A window that is never shown attaches a thread and
is never delivered to, which is the same claim GTK4 and AppKit make by attaching nothing until
their view exists. AppKit does **not** have its view by
`Created` in this tree, which corrects the design's premise: `AppKitWindowBackend` builds the
`NSWindow` and its `AppKitSkiaView` lazily in `EnsureCreated`, on the first `Show`. So AppKit is a
second exception, for the same reason as GTK4 and with the same answer: the manager attaches at the
moment the view appears (`AddViewCreatedHandler`), which is inside `Show` and still before the first
frame and without waiting for `Shown`; a window that is never shown builds no view and attaches
nothing. What the manager
does *not* do at attach time is cache a "visible" answer and keep it - visibility is a question the
gate keeps answering, for AppKit by holding `CADisplayLink.Paused` in step with the window's
occlusion and miniaturisation notifications, because a window can be covered and uncovered without
any registration changing.

**D13. Minimised, covered, restored and moved are handled by the platform's own answer plus a gate,
never by re-hooking, and a move needs nothing at all.** When a window is minimised its frames stop -
because the platform stops them (GTK: the surface stops being presented, so the frame that was asked
for is never released; AppKit: occlusion state and a minimised window; Win32: `IsIconic`) - and the
handlers stay registered. Restoration resumes at the display's rate.

Measured, that first half is true of a window that is painting and false of one that is not. On
`linux2` a minimised window invalidating once per frame stopped ticking at the minimise and resumed
at the restore - three seconds of nothing in a twenty-four second run, longest gap 3.59 s - and the
same gesture on a window whose handler painted nothing left the ticks running at a flat 60 Hz while
a screenshot confirmed the window was gone. The reason is in D8: what the compositor throttles is the
buffer commit, and a handler that asks for no buffer never meets it. So the gate question as measured
is **answered yes for minimised-and-painting and no for minimised-and-idle**, and §10 carries it in
that form. What X11 does is unaffected and was confirmed there: a window minimised through the WM
stops ticking, three ticks in five seconds, resuming on restore with the registration intact - though
that pass ran the painting harness and did not repeat it with an idle handler.

A move between monitors of different refresh rates changes nothing the manager does. On GTK and
AppKit the frame comes from the display the window is on, so the platform follows the move itself;
on Win32 the rate is the compositor's and a move does not change it - and no host in the runbook has
two displays at different rates, so on GTK4 it is still a mechanism rather than a result (§3). **The
display's rate is therefore not a parameter of the clock at all** - it is read only for the fallback's
interval (§6) and for anything that reports it. That is the strongest part of this design and the
easiest to miss: a frame clock that never asks "how fast is this display" cannot get that answer
wrong. It is also why `Window.AddLocationChangedHandler` (`Application/Window.cs:698`), which exists,
is not needed here.

**D14. Closing a window with handlers registered ends them, and the manager's own disposal is where
that happens.** The manager is window-scoped, so it is disposed with the scope, after
`WindowPhase.Disposed` (`Application/Window.cs:888-889`). The scheduler has to know, because a set
attached to that window would otherwise sit attached to a clock that will never tick (§5).

## 5. The scheduler

`AnimationScheduler` is one per application and stays that way; the frames are now per window. The
question is how one application-scoped list of `AnimationSet`s is driven by several windows' clocks.

**D15. The scheduler keeps one frame source per window and advances only that window's sets.** An
`AnimationSet` learns its window when it is constructed - from `Control.Window`
(`Core/Control.cs:955`) at the call site that builds it - and the scheduler keeps it beside the set.
A source's tick advances the sets attached to *its* window and nothing else.

**Which member carries it, exactly.** `AnimationSet` gains a constructor overload and a readonly
property, and nothing else:

```csharp
public AnimationSet()                                              // unchanged: no window
public AnimationSet(AnimationScheduler scheduler)                  // unchanged: no window
public AnimationSet(AnimationScheduler scheduler, Window? window)   // new
public AnimationSet(Window window)                                 // new: the application's scheduler

/// <summary>The window whose display drives this set, or null for the application's timer.</summary>
public Window? Window { get; }
```

`AnimationScheduler.Attach(AnimationSet set)` keeps its signature and reads `set.Window`;
`Resume` and `Restart` therefore cannot disagree with `Start` about which clock a set is on, because
there is only one place the window comes from. The five call sites that build a set are the five
`…AnimationState` classes, each of which holds the control at that moment and passes
`control.Window`: `ScrollAnimationState.cs:267`, `ExpanderAnimationState.cs:112`,
`GaugeAnimationState.cs:127`, `OverlayAnimationState.cs:111` and `ToastAnimationState.cs:151`.

The two alternatives lose on the shape of the public surface. **`Start(Window)`** moves the choice to
the moment of starting, which sounds truer to "the display it will be painted on" - and then `Resume`
(`common/AnimationSet.cs:244`) and `Restart` (`:264`) each have to carry it too, because both
re-attach through `Attach` (`:256`, `:387`); the third call site that forgets is a silent regression
to the timer, and nothing in the set can answer "which clock is this on" for a test to assert. **An
internal `Attach(set, window)`** with `AnimationSet` untouched is the smallest change on paper, and it
is not: `Attach` is already called from two places inside the set and nowhere outside it, so the
window would still have to travel from the state into the set - as a private field, which is the same
eight bytes as the property while being invisible in the API and impossible to assert. A public
property costs those eight bytes openly and makes "no window" a value a test can read rather than a
branch it has to infer.

**Nothing about it is required.** `new AnimationSet()` and `new AnimationSet(scheduler)` keep working,
and a set built either way runs on the application's timer for its whole life - which is what the
headless tests and any application animating by hand already do, and what §6 relies on. The overload
is how a caller that *has* a window says so; a caller that has none says nothing and gets the clock
that always works.

The binding is made once and never reconsidered: a set started with no window stays on the fallback
source for its whole life, and a set whose control moves to another window finishes on the clock it
started on. Both are deliberate. A migration rule would have to answer what a half-finished
interpolation means on a display that is at a different rate - the value is a position, the position
is still wanted, and the fraction of the way there is a fraction of elapsed time, so nothing is
actually lost by finishing where it began - and a control that changes windows mid-glide is usually a
control being torn down with its host. The alternative, re-tagging on `LocationChanged`-style events,
buys a case nobody has and a rule somebody would get wrong.

The alternatives, and why each loses:

- **One application frame, deduped across sources.** Any window's tick advances everything, with a
  guard so a frame is not counted twice. It is the smallest change and it is wrong in both
  directions: a 30 Hz window's set would be advanced by a 60 Hz window's ticks - computing values
  nobody sees - and a 60 Hz window's set would be advanced by a 30 Hz window's ticks, so the smooth
  window would move in the slow window's steps. The dedupe also has to define "the same frame" for
  two clocks that were never synchronized, which is a heuristic dressed as a rule.
- **Moving the scheduler per window.** Each window gets its own scheduler and one clock, which is
  clean locally and wrong globally: the application-scoped singleton is what
  `AddAnimations()` registers and what every consumer resolves
  (`AnimationScheduler.cs:200-201`, `ScrollAnimationState.cs:112`, `:222`), and two windows
  animating one value would then be on two clocks that drift apart. A scene that moves together is
  the reason there is one scheduler at all.

Two windows at different rates each advance their own sets at their own rate, which is what each
window's display can show. A minimised window's sets simply stop advancing; their wall clock does
not, so on restoration the first frame finds them past their end, they finish, and `End()`
(`common/AnimationSet.cs:282`) runs the finished handler and releases the display - the content was
already where it was going and the user was not watching. A window that closes takes its sets with
it: the scheduler drops the source and calls `End()` on every set attached to it, so a disposed
control is not left mid-glide and `ScrollAnimationState` sees the same completion it sees for any
other stop.

**D16. `AnimationScheduler.FrameInterval` stops being the clock's rate and becomes the fallback's
only.** With a window source in place, the interval is the platform's and the property has no effect
on it, which the property's own documentation is where to say. It keeps existing because it is what
the default source honours (below) and what a test sets to make the timer path deterministic; a
replacement that only affects the fallback is a smaller change than a new name for the same thing.

**D17. `AnimationSet`'s duration stays wall-clock, and this design does not touch it.**
`GetElapsedTime` (`common/AnimationSet.cs:350`, `:443`) is unchanged. The frame clock changes when a
value is computed, not how time is measured. A 200 ms glide on a 32 Hz display now takes ~200 ms
across about seven frames instead of ~200 ms across twelve ticks, of which the display showed six.
That half of the work disappearing is the *point*; the duration being unchanged is what keeps
`SMOOTH-SCROLLING.md` §11's numbers meaning what they say.

One consequence worth stating because it is visible: on a slow display a glide is now sampled fewer
times - seven eased positions rather than twelve - and that is correct rather than worse. There is
nothing to show between two frames, and easing a value that is never painted is not smoothness.

## 6. The fallback

**D18. The timer stays, and the frame manager upgrades it per window.** `IAnimationFrameSource` is
untouched, and everything that has no native clock keeps the timer:

- a set with no window - application code animating by hand, a control that is not in a host yet;
- a window whose scope has no `IFrameRequestManager` - the headless backend registers none;
- a backend or a window that declines, including the Win32 case where composition is off.

The upgrade happens where the scheduler activates a set: it asks the window's scope for an
`IFrameRequestManager` and, when there is one, uses a window-scoped `IAnimationFrameSource` adapter
over it for that window's sets. The adapter is what `Start(interval, tick)` / `Stop()` mean in terms
of `AddFrameRequestedHandler` - `Start` registers, `Stop` disposes the token - and the `interval` it
is given is ignored, which is the correct thing to do with a request the platform has answered
better than we asked.

The alternative arrangement - frame manager by default, timer only for backends that admit they have
nothing - reads better and is worse in practice. It makes every window's first frame depend on a
scoped resolution that can legitimately be absent, so "absent" has to mean "silent no clock" rather
than "slower clock", and an application whose backend forgot to register would freeze instead of
falling back. The timer is the safe default precisely because it is the thing that always works.

The fallback is not asked to match the display either. It runs at
`DefaultFrameInterval` (`AnimationScheduler.cs:114`) and `FrameInterval` can retune it, and that is
the end of its ambition: it is told an interval because it cannot be told a frame.

## 7. Smooth scrolling

`SMOOTH-SCROLLING.md`'s rule - a glide reads `ScrollAnimationOptions` once, when it starts, and
never per frame - is untouched. The clock changes how often the frame arrives, not what a frame
reads, and a faster or slower clock gives that rule more or less to do, never a different rule.

Its §9 records the frame cost as the one thing it could not measure: "the frame time of a
`VirtualList` glide ... has not been measured". This work makes that measurable, in three numbers
that the same harness can now produce:

1. **Ticks per glide against frames presented per glide.** Today they are two different numbers by
   construction - a 60 Hz timer on the 32 Hz host of §10 produces roughly twice the ticks. After
   this, they should be equal, and a count that is not equal is a bug in the manager rather than in
   the animation.
2. **The interval between ticks against `Screen.RefreshRate`.** Median and p95, per window.
3. **The glide's wall-clock duration**, which must stay at the requested 200 ms while the frame count
   changes with the display. This is the one number that proves the clock did not become the
   timeline.

The per-frame *cost* (one `Invalidate`, one `PlaceBars`, one `NotifyLayoutCompleted`) is unchanged by
this design and is now measurable against a known frame count, which is what §9 wanted.

## 8. Cost

**D19. The interface is core surface that every application that names a backend pays for, and the
claim it must defend is narrower than "pays nothing".** By rung
([FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) §4) this is not a clean rung-1 feature and it should
not be described as one. Every backend registers its implementation unconditionally in
`RegisterServices`, so the interface, the token and the chosen backend's implementation are retained
in every application that references a backend, whether or not it animates. What *is* rung 1 is
everything else: no member is added to `Control`, `UiHost`, `Window` or `Application`, and the
animations feature keeps its opt-in, so nothing in the animation path is retained by an application
that never calls `AddAnimations()`.

| Piece | Where | Rung | Retained when |
| --- | --- | --- | --- |
| `IFrameRequestManager`, `FrameRequest` | `Kolvir` | 1 except for reachability from the backend's registration | always, once a backend is referenced |
| The backend's implementation and its interop | one per backend | same | always, once that backend is referenced |
| Per-window instance and its counter | `AddWindowScoped`, resolved lazily | per window | a window that resolves it |
| Native facility: tick id / display link / thread | the backend | per window or per application | only while a handler exists |
| The adapter and the per-window sources | `Kolvir.Feature.Animations` | 3, behind `AddAnimations()` | only when opted in |

The policy's own number for the animation clock is the one to quote, and to re-measure:

> The use check is the same fixture with the package referenced, `AddAnimations()` called and one
> eased animation started: it publishes at 3,438,080 bytes, so the feature costs 237,056 bytes when
> an application actually uses it … and the whole of the timeline, its easings, its blends and one
> `TimeProvider`-driven frame clock.
> ([FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md), "A feature that is not opted into is trimmed
> where it lives")

That number already contains a frame clock. What this adds is that the clock moves: the *timer* half
of it leaves the feature's retained set when a window source is in use, and the per-frame plumbing
arrives in the backend instead - where it is already resident, because every backend is. The
prediction to measure is that the feature's published size falls slightly and the base three
images rise slightly, with the fixture's number for `Kolvir.Minimal` the one that matters, because
it is the only row that answers "did anything become always-retained". The `Kolvir.Minimal` fixture
is one window and one label with no animation (`demo/Kolvir.Minimal/Program.cs:39`), so it cannot
construct the per-window path; its delta answers the always-retained question and nothing else.

**Measured for the Win32 layer, and it is the layer that paid.** The four layers below it measured
zero on `Kolvir.Minimal`, twice over: GTK4's and AppKit's managers are registered from their own
backends, which that fixture does not reference on Windows, and the contract and the scheduler are
either in core or behind `AddAnimations()`. Win32 is different because
`Win32ApplicationBackend.RegisterServices` is reachable from the container build, so the trimmer
cannot prove the manager away. Published with `dotnet publish -c Release -r win-x64
-p:EmbedSkiaSharpNative=false` from two build roots of equal length (68 characters), the fixture at
the parent commit and at this one:

| Measurement | Bytes |
| --- | ---: |
| `Kolvir.Minimal` before this layer | 3,985,920 |
| `Kolvir.Minimal` after this layer | 4,004,352 |
| Delta | +18,432 (+0.46 %) |

The 512-byte alignment the policy warns about is what makes this quotable: 18,432 is 36 steps of it,
far above the method's resolution, and the same figure came out of two publishes. Nothing new is
shipped as a native asset - `dwmapi.dll` and `user32.dll` are operating-system components - and the
publish with `-p:TrimmerSingleWarn=false` produced no IL2xxx/IL3xxx warning at all, which is the
half of the policy's check that says nothing was rooted accidentally. The honest reading of the
number is the one the design predicted: not a rung-1 feature, and not hidden. What it does *not* say
is that an application pays at run time - the thread still exists only while a handler does, measured
on this box as 20 threads at rest, 21 with one handler and 19 after the last release (§10).


**The runtime claim, stated exactly:** an application that animates nothing pays nothing at run
time - no thread, no timer, no tick callback, no display link, not one call into the platform per
frame - because the manager is resolved only by a window that animates and the facility is attached
only by a registration. It does not pay nothing in *bytes*. Those are two different claims and only
the first one is unqualified.

## 9. Testing

**In core (`tests/core/Kolvir.Tests`), against a fake manager.** A `FakeFrameRequestManager` that
implements the interface and lets a test deliver a frame on demand buys:

- the token: add, dispose, dispose again (a no-op), remove by token, `IsPending` at each step;
- two registrations of the same delegate getting two frames and one removal leaving the other;
- registration order, and a handler that disposes its own token mid-frame not disturbing the others;
- a handler that throws being reported once and the remaining handlers still running - asserted as
  "the rest ran", not as "no exception escaped", because `HandleNativeBoundary` is the in-tree way an
  exception leaves;
- a handler that asks for a frame from inside a frame getting one dispatch and not two, which is
  what a modal dialog's nested loop would otherwise cause;
- every handler and every member running on the calling thread;
- a forced tick running each handler once, in registration order, counted apart from the frames the
  display announced, and a manager with no handler dispatching nothing and attaching nothing;
- a forced tick from inside a dispatch throwing rather than recursing, one from another thread
  throwing with the thread rule in its message and running no handler, and one from a process with
  no application throwing for the same reason;
- a forced tick and a real tick each delivering once in either order, which is the property that
  makes forcing a tick safe to interleave with the clock.

**A control's floor is measured against a clock the test owns.** A speed the application sets on
`BusyIndicator.AnimationSpeed` or `ProgressBar.MarqueeAnimationSpeed` is a floor on how often the
control advances, and a test that sleeps for the short side of one cannot promise it stayed under
the floor: `Thread.Sleep` guarantees at least the time asked for and never an upper bound, so on a
contended runner the floor elapses and the test - correctly - reports that time passed. Both controls
therefore read an internal `TimeProvider`, defaulting to `TimeProvider.System` so nothing changes for
an application, and the tests hand in a clock they advance by hand: a 20 ms gap is then 20 ms, and
the assertion is about the floor rather than about the runner's scheduling. The seam is per control
rather than a process-wide static like `UndoClock`, because a suite that runs two controls on two
clocks would otherwise share one - and because the public API does not have to grow for it.

The same clock makes a *forced* tick's advancement exact rather than approximately right, which is
the assertion D20 needs and why the two controls expose their phase to their own test assembly.
`AForcedTickTurnsTheSpinnerByTheTimeThatPassedAndTheNextAddsToIt` (`BusyOverlayTests`) and
`AForcedTickAdvancesTheMarqueeByTheTimeThatPassedAndTheNextAddsToIt` (`ProgressBarTests`) each
advance the test's clock by 500 ms, force a tick and assert the phase is the 0.45 or 0.40 those five
hundred milliseconds buy, then advance by 300 ms, force a second tick and assert the sum. Nothing is
delivered in between: the fake's facility is attached and silent, which is what a paused clock looks
like, and the only dispatch is the forced one. A test that asserted "a repaint was asked for" would
pass on a forced tick that advanced by one nominal interval; asserting the phase is what makes the
real-time rule the thing under test.

The same reasoning does not reach the Win32 frame clock's thread lifetime, which is asserted on the
thread itself instead: the clock exposes its loop thread to its own test assembly, and a joined
thread is not alive. The one measurement in that file that stays wall-clock is the thousand-cycle
test's processor-time comparison, which is a rate over an interval of the process's own CPU time and
has no clock to inject.

**In `tests/features/Kolvir.Feature.Animations.Tests`, through the existing harness.** The
`ManualFrameSource` tests must not need changing - that they do not is the proof that §6's fallback is
the same clock as before. New:

- two windows, two sources, one set each: window A's tick advances A's set only, and B's set is
  untouched;
- a set with no window uses the default source, still driven by hand;
- `FrameInterval` has no effect on a window whose source is the manager;
- a window whose source is dropped ends its sets: the finished handler runs, the display is released,
  and the set is not advanced again;
- a minimised window's set is not advanced while its clock is stopped, and completes on the first
  frame after restoration.

**In `tests/backends/Kolvir.Backend.Win32.Tests`, headlessly.** The interop sits behind an internal
interface so no DWM is needed: that the thread starts on the first registration and is gone after the
last, that a frame is coalesced while the UI thread is busy, that the visibility gate is consulted
before every dispatch, and that a missing `DwmFlush` or a disabled composition falls back to the
timer. What it cannot prove is cadence - see §10.

As built (layer 5 and D20), that is five files and twenty-four tests, and each pins a decision rather
than a line of code:

- `Win32FrameClockTests` - no subscription means no thread (`Waits` stays zero); the first
  subscription starts it; two subscriptions share one thread and one frame reaches each; the last
  release stops the loop before it returns; two hundred add/remove cycles leave nothing spinning;
  and a registration after the last release starts the thread again. The join is asserted on the
  thread itself - the clock hands its loop thread to the test, and a joined thread is not alive -
  so the check is a fact rather than a sample of a wait count.
- `Win32FrameDeliveryTests` - the frame thread is not held for a frame it has just queued (asserted
  directly: the call returns and the queued frame still runs its handlers once); a second frame while
  one is in flight is dropped; a delivered frame lets the next one through; a frame that could not be
  queued is dropped rather than waited for; a hidden window queues nothing; a window hidden while its
  frame is queued is not delivered to; and a reset clears the flag so the next registration can queue
  a frame of its own.
- `Win32FrameGateTests` - no handle is closed; a plain window is open; minimised and cloaked are
  each closed; restoration reopens it without anything being re-attached; a recreated window is
  asked about its new handle; a closed window is closed.
- `Win32FrameServiceRegistrationTests` - a composing desktop gets a window-scoped manager and an
  application-scoped clock; composition off and a missing `DwmFlush` each produce neither, so the
  scheduler's timer is the whole fallback.
- `Win32FrameForcedTickTests` - a forced tick beside a real `Win32FrameDelivery` whose frame is still
  queued: the handlers run once for the force, the queued frame still delivers once when the UI
  thread takes it, the flag is down afterwards so the next pass queues as usual, and a force between
  two arrivals does not clear the flag that bounds the hop at one.

What only a real display can prove, and what a run on this box did prove (numbers in §10): that
`DwmFlush` really paces at the compositor's rate, that the interval the manager delivers agrees with
it, that a real minimised window (`IsIconic` on a live handle) stops and a restore resumes, that the
process gains exactly one thread when the first handler registers and loses it after the last
release, and that a slow handler actually lowers the delivered rate. None of those is a unit test's
to assert: three of them are numbers about a compositor, and the fourth is a count of a process's
threads.

**AppKit has no display-free half to test here.** `tests/backends/Kolvir.Backend.AppKit.Tests`
targets `net10.0-macos` self-contained with the host's runtime identifier, so off macOS it does not
build at all (NETSDK1082: there is no `Microsoft.macOS` runtime pack for the host RID), and its own
rule is to never construct an `NSView`, because MSTest runs on a pool thread and AppKit throws off
the main thread. `AppKitFrameRequestManager` creates the display link from the view, adds it to the
run loop and reads the window's occlusion state, so the attach edge, the `Paused` gate and the
invalidate-on-last-removal are main-thread work for the harness. What can be asserted without a
display is `FrameRequestHandlers` - the registration state machine, the token edges and the
per-handler guard - and that remains covered in core.

**Nothing on GTK4.** There is no GTK4 test project - `tests/backends` holds the AppKit pair and the
Win32 one and nothing else - so the GTK4 implementation is verified on hardware or not at all. That
is the strongest argument for the hardware pass below being mandatory rather than nice to have. What
GTK4 shares with the other two - the token, the ordering, the per-handler guard - is
`FrameRequestHandlers`, and that is covered here in core; the manager's own half is a count, a
widget and a callback id, none of which exists without a display. What
GTK4 does share with the other two - the token, the ordering, the per-handler guard - is
`FrameRequestHandlers`, and that is tested here in core; the manager's own half is a count, a widget
and a callback id, none of which exists without a display.

## 10. Hardware

Every number here was measured on the host it names, in the session that ran the pass, and every one
of them is reproducible with the commands recorded in [TESTING-RUNBOOK.md](TESTING-RUNBOOK.md) - "The
Windows box", "Frame timing" there, and the "Frame timing" section under `linux` and `linux2`.

**The Windows box is this machine,** so a session created in this project can verify the Win32
implementation rather than describing a host it does not have. What it is: Windows 11 Pro 26H2 build
26300.9974, x64, a 13th Gen i9-13900K, one attached display (`\\.\DISPLAY17`, primary) delivered by
an RDP virtual adapter, **3840 x 2160 at 192 DPI (200% scale)**, and **32 Hz** - the only mode the
adapter reports. That last fact is the interesting one: 32 Hz is not a number any design would
choose, it is a rate below 60, and it therefore *can* distinguish a clock that follows the display
from one that ticks at 60.

Measured, 120 samples each:

| Facility | Median interval | Min | Max | Implied rate |
| --- | --- | --- | --- | --- |
| `DwmFlush`, composition on | 31.27 ms | 29.62 ms | 32.84 ms | 32.0 Hz |
| `D3DKMTWaitForVerticalBlankEvent` on `\\.\DISPLAY17` source 0 | 31.24 ms | 30.82 ms | 31.72 ms | 32.0 Hz |
| High-resolution waitable timer at 16.67 ms | 16.06 ms | 15.90 ms | 16.58 ms | 62.3 Hz |
| `Thread.Sleep(1)` | 14.91 ms | - | - | the 15.625 ms system period |

Read together, those rows say four things the design leans on. The compositor really runs at the
display's reported rate, and both candidate facilities agree with it - so on **this** host the
per-desktop and per-display options are indistinguishable, exactly as premise 2 anticipates, and this
host cannot be used to argue that they are equivalent on a mixed-rate desktop. The high-resolution
waitable timer honours 60 Hz even on a 32 Hz display, so the existing scheduler is genuinely
producing about twice the frames the display can show: the 60 Hz timer is not the bottleneck and
never was. And the system timer period is still 15.625 ms, so anything built on `Sleep`-class waits
in this tree would round 16.67 ms to 31.25 ms - which is what `Win32TimerBackend`'s
`CreateWaitableTimerExW` path already avoids (`Win32TimerBackend.cs:60`).

**What a session on this machine can verify**, through the public API and the demo:

1. **Frames delivered against the display's rate.** A harness registers a handler, counts frames for
   ten seconds and reports the mean interval; it must read ~31.3 ms, not ~16.7 ms. That is the whole
   difference between this work and the timer, and this host can see it.
2. **A minimised window stops delivering.** Register, count, minimise with `SetWindowPos`
   (`SWP_MINIMIZE`) or `ShowWindow`, count again: zero, and nothing raised while it is down.
3. **A window with no handlers costs nothing.** Start the demo, do not animate, and compare the
   process's thread count and CPU time against a build without the manager; the thread the design
   adds must not exist until something registers.
4. **A glide's duration stays wall-clock while its frame count follows the panel.** A 200 ms glide on
   a 32 Hz display must take ~200 ms across about seven frames, where today's timer produces twelve
   ticks. Measure the duration with the same `TimeProvider` the animation uses, and the frames by
   counting the handler.
5. **The present-path cross-check** of §3: the manager's cadence and the GL present path's should
   agree, since both are waiting on the same compositor. A disagreement means one of them is not
   where it is thought to be.
6. **Real input.** A wheel turn injected at the window's centre (`SetCursorPos` + `mouse_event`, both
   already in the runbook) drives a glide, which is what makes the measurement a measurement of the
   application rather than of a harness. It needs a session with an input desktop, which an agent
   session on this box may not have; the runbook's Windows section gives the probe and the four
   answers that say so.

**Measured again after layer 5 was built**, in the session that built it, and reported because it
corrects one of the numbers above rather than confirming it. The same 120-sample `DwmFlush` loop,
run against the same display, read **93.57 ms median** (min 80.28, max 103.97) - 10.7 Hz, not
31.27 ms. The compositor's rate on this box is therefore not a constant: it was 32 Hz when the
design was measured and 10.7 Hz later on the same RDP adapter, with nothing about the display
changed. That pass was one **without an input desktop** - the runbook's probe answered `(0, 0)` for
the pointer and `OpenInputDesktop` failed - and layer 7 measured the same adapter again at **192
frames in 6.000 s, mean 31.25 ms (32.0 Hz)**, in a session that had one. The pair is recorded with
its conditions rather than as a cause: the presentation state is the difference anyone has noticed,
and nobody has run the probe with the session deliberately disconnected to watch the rate change, so
whether being presented is *why* is unproven. What that makes safe to say is narrower and more
useful - the compositor's pass rate depends on what it is doing, so a cadence measurement here means
nothing without the session's presentation state beside it ([TESTING-RUNBOOK.md](TESTING-RUNBOOK.md),
"Frame timing"). That makes the *comparison* the useful number rather than the absolute one, and the
manager was measured against the compositor rather than against a remembered figure:

| What was measured | Result |
| --- | --- |
| Raw `DwmFlush`, 120 samples, no manager | median 93.57 ms (10.7 Hz) |
| The manager, one window, idle | 21 frames / 2.00 s, mean 95.24 ms - the compositor's interval plus the delivery hop's couple of milliseconds |
| The manager, a handler that sleeps 300 ms | 4 frames / 1.50 s, mean 375.00 ms - the wait really does restart after the handler returns |
| The manager, the window minimised | 0 frames / 1.00 s, and delivery resumed on restore |
| A real 200 ms `ValueAnimation` from the scheduler, through the manager | finished after 240.8 ms of wall clock across 4 frames - the duration is time, the frame count is the compositor's, where the timer would have produced about twelve ticks |
| Process threads, at rest / one handler / after the last release | 20 / 21 / 19 - the thread appears with the first handler and does not survive the last |
| Allocation, one window, 58 frames in 5 s | 7,344 bytes over 58 frames - 127 a frame; the same loop with no manager, 0 |

The row that matters most for the design is the third: 375 ms is 300 ms of handler plus one
compositor interval, which is D10's slow-handler row as a measurement rather than as an argument,
and it is also the row that would read ~95 ms if the frame thread were racing ahead of the UI
thread instead of waiting for it. The first two rows together are the present-path cross-check of
item 5 above: the manager's interval is the compositor's, because the only thing between them is one
`WM_APP_INVOKE` hop. The fourth row is D17 as an application sees it, and it is the one that also
proves the teardown: the set's own completion released the last token, the thread was joined, the
finished handler ran and `Exit` returned normally. The last row is the one that corrects D10 rather
than confirming it: a delivered frame allocates, because the marshal is `Application.BeginInvoke`,
and 127 bytes is what that costs. The control run of the identical loop with no manager allocating
nothing is what attributes the bytes to the frame and not to the measuring code. What these numbers
do not say is how a *glide* feels under real input (item 6) - that needs a session with an input
desktop, which an agent session here may not have.

**What a session on this machine cannot judge**, stated plainly rather than assumed: whether it
feels right with a real mouse and a real panel - the display here is an RDP virtual adapter, so
"feel" is a compressed video stream's feel; anything about a 60, 120 or 144 Hz panel, because this
host has one mode at 32 Hz and offers no other; a mixed-rate desktop, because there is one display
and the per-desktop choice is therefore untested against the per-display one; and whether the 32 Hz
is a vblank at all rather than the remote session's frame timer, because both facilities agree with
it but nothing in this session can tell those two apart. A composition rate that moves between
sessions, as it did, is evidence for the last of those rather than against it.

**`macvm`** covers AppKit: the display link firing at the display's rate, that its selector arrives
on the main thread, that the occlusion and miniaturisation gate stops delivery and restoration
resumes, that disposing the last token invalidates the link, and the `PreferredFrameRateRange`
question, on a VM with the same caveats `SMOOTH-SCROLLING.md` §11 already records for it.

**`linux` and `linux2`** cover GTK4, and they are the only verification it gets, because there is no
GTK4 test project. They are also not interchangeable, and the difference is the whole of D8's
qualifier: `linux` is GNOME on X11 with no compositor running, at 50 Hz, and `linux2` is GNOME on
Wayland with Mutter compositing, at 60 Hz.

| | `linux` | `linux2` |
| --- | --- | --- |
| Host | Ubuntu 24.04.5, GNOME 46, **X11, no compositor**, GTK 4.14.5, one output `rdp0` | Ubuntu 26.04.1 (kernel 7.0.0-43), GNOME Shell 50.1 / Mutter 50.1, **Wayland**, GTK 4.22.4 |
| Panel | 3840 x 2160 at **50.00 Hz**, the only mode | 2560 x 1600 at **59.9866 Hz** - Mutter's `DisplayConfig.GetCurrentState` (59.986587), `Gdk.Monitor.get_refresh_rate()` (59986 mHz) and `wp_presentation_feedback` (16.670393 ms) all agree |
| One `Invalidate` per frame, three runs each | 9.49 ms (105 Hz), 10.95 ms (91 Hz), 9.91 ms (101 Hz) over 10 s | 16.765 ms (59.65 Hz), 16.701 ms (59.88 Hz), 16.678 ms (59.96 Hz) |
| Handler that paints nothing | 4.92 ms (203 Hz) and 5.94 ms (168 Hz) over 12 s | 16.667 ms (59.998 Hz) and 16.667 ms (59.999 Hz), sd 0.50 |
| Paints per tick | 914 ticks to 914 paints | 1:1 on every run |
| `GDK_DEBUG=frames` | `refresh_interval=20.0` while scheduling at ~5 ms | `refresh_interval=16.7` on all 423 frame lines, with real `present=` timestamps |
| Kolvir-free GTK4 control | 6.95 ms (144 Hz); 8.01 ms (125 Hz) with a `queue_draw` per tick | 16.6673 ms painting and 16.6669 ms idle with 0 snapshots - within 0.4 % of the manager in both states |
| Minimise through the WM | ticks stop (3 in 5 s), resume on restore, registration intact | painting: ticks stop (3 s of nothing, longest gap 3594.9 ms), resume on restore. idle: ticks never stop, a flat 60 a second |

Read across the rows, that is three findings. On `linux2` the tick is the compositor's presentation
clock: it read 16.765 to 16.678 ms painted against a 16.670 ms panel, a control that contains no Kolvir
at all agreed with the manager within 0.4 % in both states, and under llvmpipe CPU load it followed the
rate the renderer could sustain rather than free-running - one run read 60, 60, 58, 42, 44, 52, 43, 43,
45, 42 ticks a second, seven of its ten seconds at 42-52 Hz, which is the throttling working. On
`linux` it is not the panel's clock at all: 91 to 105 Hz painted and 168 to 203 Hz idle on a 50 Hz
display, with the same behaviour from a probe written in PyGObject as a `Gtk.ApplicationWindow` and an
`add_tick_callback` and nothing else, so what is being measured there is GDK's fallback timer and not
this feature. A handler that slept 8 ms on that host read 763 ticks in 10 s, 13.1 ms, which is
handler-bound rather than timer-bound and so is the slow-handler behaviour the design wants; a 200 ms
glide landed bit-exact at 206 ms against its timeline, which is time as `AnimationSet` measures it and
not a count of ticks.

The gate question D13 states comes out split, and the last row above carries both halves: **yes for
minimised-and-painting, no for minimised-and-idle.** A minimised window that was invalidating every
frame stopped ticking and resumed at the restore; the same gesture on a window whose handler painted
nothing left the ticks running while a screenshot confirmed the window was gone, because what the
compositor throttles is the buffer commit. No code changed for it, because the gate is still the right
one for the case the design exists for - an animation is running, so every tick is painted - and a
window whose handler paints nothing is not asking for a frame, so no frame's absence is a defect.

What neither host could establish: the move between displays of different rates, because each has one
output at one mode. `linux2` answered the Wayland half of the *minimise* question; nobody has answered
the move, so "the clock follows the monitor the window is dragged to" is still unmeasured on GTK4. Nor
is a tick per paint a proof that the callback runs before the paint; it is what the ordering predicts
and what was seen, and the ordering itself is still read out of GTK.

**And one observation that is not this feature's.** On `linux2`, every harness run that ended through
`Application.Exit()` died with SIGSEGV (139) *after* printing its result - including a run with no
frame request registered at all - while `Environment.Exit(0)` exited cleanly and the pure-GTK4 control
exited cleanly; an earlier `linux` pass had recorded one unreproduced segfault of the same shape. It is
a Kolvir shutdown path that exists with or without a frame manager, it is recorded here so that no
later pass reads it as this stack's defect, and nothing here diagnoses it.

## 11. Not decided

- **The per-display Win32 upgrade.** `D3DKMTWaitForVerticalBlankEvent` is measured, working here, and
  not chosen, for the support reason §3 gives. If a mixed-rate Windows desktop ever has to be served
  properly, that is the mechanism, behind the same manager interface, with `DwmFlush` as its fallback
  - and the decision needs a machine with two displays at different rates, which no host in the
  runbook is.
- **A composition that goes away at run time on Win32.** Layer 5 detects composition when the
  container is built, which is the only place the answer can be "no manager, so the timer" for a
  scheduler that asks once per set (§6). A desktop that turns composition off afterwards leaves the
  manager chosen and the wait failing: nothing is dispatched, the loop backs off a step, and no
  timer takes over. Whether it should - and how, without a second clock the scheduler does not know
  about - is unanswered. It is worth noting that Windows 8 and later do not let a user turn
  composition off, so this needs a session type rather than a setting to happen at all.
- **A settable time source, and with it deterministic frame intervals.** D20's forced tick advances
  by real elapsed time, so it cannot be used to *sample* an animation: a test that wants "one frame"
  to mean exactly 16.666 ms needs a `TimeProvider` the animation path reads and the test owns, in
  place of `TimeProvider.System` at every point between a control's measurement and its phase. That is
  a feature of its own - the controls already take the clock (the floors), the timeline does not -
  and it is deliberately not half-built here. A virtual clock would also make a forced tick's
  meaning ambiguous, which is why D20 is written down as "real time, and a jump is correct" rather
  than left to the first reader to infer.
- **A frame timestamp, and with it velocity.** §2 D5 defers it. The design that would need it is the
  momentum work `SMOOTH-SCROLLING.md` §12 defers, and adding a parameter to the handler is a breaking
  change to a shape that will by then have a consumer - which is an argument for getting it right the
  first time and an argument for not guessing now.
- **Whether `AnimationScheduler.FrameInterval` should be deleted** once a window source exists for
  every window an application animates. It is kept in §6 as the fallback's interval; a later version
  that can prove the fallback is unreachable can remove it.
- **What a registration on a minimised window should do at the moment it is made.** The proposal was
  that it simply waits and the platform decides. Win32 answers it as measured (no frames for a second,
  resuming on restore) and GTK4 answers it in two parts (§10): a minimised window that is painting
  stops ticking, and one that is idle keeps receiving ticks that paint nothing - harmless, and not
  zero. AppKit, where the gate is `OcclusionState` and `IsMiniaturized` rather than a clock's
  suspension, is still unverified.
- **Whether a window should gain `Visible`/`Hide`**, which is what `WindowPhase.Hiding` and `Hidden`
  are reserved for (`Hooks/WindowPhase.cs`). Out of scope here, and the manager does not need it: the
  platform's own visibility answer is the one that matters, and it is the one that knows about
  occlusion, which a Kolvir-level `Visible` flag never would.
- **The animation *policy* on a frame clock.** Nothing here decides whether an application should
  animate on a 32 Hz display at all, or whether a glide should shorten when frames are scarce. Those
  are `SMOOTH-SCROLLING.md`'s questions and this design deliberately does not reopen them.
