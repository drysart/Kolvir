# Smooth scrolling

Status: implemented. The core seam in sections 2-7 is `ScrollBars`, `IScrollHost`, `ScrollCause` and
the three containers; section 8 is `Kolvir.Feature.Animations`, including the bootstrap of D16, which
is the mechanism that installs the feature on containers nobody told it about. Two claims are still
debts and both say so where they are stated: the hardware pass in section 11 has not been run, and the
cost of a frame in section 9 is unmeasured. Every `file:line` resolves in the tree this note was last
edited against. Paths are given relative to the repository root, with `Controls/`, `Core/`,
`Multiline/`, `Menus/` and `Undo/` shorthand for `src/core/Kolvir/`, `common/` for
`src/features/Kolvir.Feature.Animations/`, and `AppKitSkiaView.cs`/`Gtk4SkiaView.cs` for the two
backend views of those names.

This is the scrolling container gaining a second position - the one the user sees, which can lag
the one the application asked for - and `Kolvir.Feature.Animations` driving that second position a
frame at a time. It is the same split `Expander` already makes between `IsExpanded` (the target) and
`ExpandProgress` (what is drawn), applied to a seam that three containers share.

## 0. Premises

These are given by the request and are not argued here:

1. **What animates.** Mouse-wheel and keyboard scrolling. `ScrollTo` stays exact and instant by
   default; a thumb drag is always instant. In addition the feature offers an explicit animated
   assignment (a settable property taking a whole position, and methods mirroring `ScrollTo` and
   `ScrollBy`).
2. **Parameters.** Settable application-wide, overridable per control through extension properties
   on `Control`.
3. **Scope.** `Panel` (and `StackPanel`, which derives) and `VirtualList` (and `ListBox`, which
   derives) animate wheel and keyboard scrolling. `TextBoxMultiline` joins for the wheel only;
   caret-following stays instant. `MenuView` is out of scope: it scrolls through its own private
   `_scroll` field (`Menus/MenuView.cs:53`, `ScrollOffset` at `:135`) rather than the shared helper,
   and wiring it is a separate later step.

   One part of this is now narrower, by the user's decision: `Panel` animates the **wheel only**.
   It has no keyboard scroll path to animate, and giving it one is a later control feature (§12).

## 1. What is there today

Verified in this tree; these are the facts every decision below rests on.

- **No scroll position on `Control`.** `Control` has no offset of any kind. The position lives in
  `internal sealed class ScrollBars` (`Controls/ScrollBars.cs:23`), and exactly three types own one:
  `Panel` (`Controls/Panel.cs:37`, constructed at `:70`), `VirtualList`
  (`Controls/VirtualList.cs:36`, `:75`), and the text box's multi-line state
  (`Multiline/TextBoxMultiline.cs:48`, `:73`). The last one constructs the helper over the
  `TextBox` itself, so the *control* that owns the helper is the `TextBox`, while the wheel and
  caret paths that drive it live in the internal feature class.
- **The helper holds the assigned position and derives the painted one.** `_horizontalOffset` and
  `_verticalOffset` (`ScrollBars.cs:37-38`) are what a caller asked for; `_childOffset` (`:41`) is
  computed from the displayed pair at three places - the unsized pass (`:234`), after a layout
  clamps the range (`:305`), and in the tail `ScrollTo` and `SetDisplayOffset` share (`:482`).
  `ChildOffset` (`:167`) is what everything downstream reads.
- **Painting and hit testing read the derived value.** `Control.GetChildOffset`
  (`Core/Control.cs:785`) is the framework's question "where did you paint this child", consulted
  when mapping a point (`:1062`), when a child asks for its own position (`:3883`, `:3913`), and by
  the host (`UiHost.cs:3234`). It is implemented by `Panel` (`Panel.cs:497`, returning
  `ContentOffset` at `:549`) and by `VirtualList` (`VirtualList.cs:721`).
- **A `Panel` needs no layout to scroll.** Children are arranged in content coordinates and painted
  through the offset, which is why `ScrollTo` arranges nothing (`ScrollBars.cs:319-363`).
- **A `VirtualList` computes geometry from the offset.** `GetItemRect` (`VirtualList.cs:418`),
  `IndexFromPoint` (`:435`), `TopIndex` (`:199`), `EnsureVisible` (`:459`), the visible-row range
  (`:1117`) and the paint of a single row (`:1525`) all derive from the offset. Section 7 is the
  audit of which of those may read the lagging position.
- **The two containers disagree about the unit of the offset.** `Panel.HorizontalOffset` and
  `VerticalOffset` (`Panel.cs:168`, `:174`) are in content space, divided by `ScaleFactor` at
  `:601`; the wheel converts its delta into that space before scrolling (`:693`, `:701`).
  `VirtualList.VerticalOffset` and `HorizontalOffset` (`VirtualList.cs:266`, `:269`) are raw pixels.
  `TextBoxMultiline`'s (`:158`, `:161`) are raw pixels too.
- **The bars are written, not read.** `PlaceBars` assigns `bar.Value` (`ScrollBars.cs:696`), and only
  `ScrollBar.SetValue(value, userInitiated: false)` (`Controls/ScrollBar.cs:479`) is used by the
  `Value` property (`:148`) - which deliberately does not raise the scroll handler
  (`:62`, `:59-62`). Only a real thumb drag reaches `OnBarScrolled` (`ScrollBars.cs:700`). There is
  no feedback loop to close.
- **Layout clamps after the anchor has had its say.** `Layout` clamps both offsets after `settled`
  (`ScrollBars.cs:298-304`), and `ScrollAnchor` calls the panel's public `ScrollTo` from inside that
  callback (`Controls/ScrollAnchor.cs:75`, `:140`), i.e. during a layout pass.
- **A repeated scroll that changes nothing does nothing.** `ScrollTo` returns before touching
  anything when the clamped target equals the assigned position (`ScrollBars.cs:342-344`) - unless
  the displayed pair is held, where the request is the whole point: `ScrollTo` is exact, so asking
  for the offset already assigned is how a caller cancels a motion on its way to it. The "re-clamp"
  calls a container makes after a change - `TextBoxMultiline.cs:594`, `:636`, `:645` - therefore do
  not disturb anything when there is nothing to clamp.

## 2. The two positions

**D1. `ScrollBars` keeps the assigned offset and a displayed offset, and derives `ChildOffset` from
the displayed one.** Today one field serves both purposes. The change is a second pair -
`_displayHorizontal`, `_displayVertical` - and the rule that `_childOffset` is computed from the
displayed pair in all three places that compute it (`ScrollBars.cs:234`, `:305`, `:482`).
`HorizontalOffset`/`VerticalOffset` keep reporting the assigned pair, and `CanScrollVertically`
(`:169`) and both `Max…Offset` (`:174-180`) keep computing from the assigned pair and the extent.

That split is not cosmetic: several call sites compare the offset before and after a scroll to
decide whether they consumed the input (`Panel.cs:692-694`, `VirtualList.cs:885-887`,
`TextBoxMultiline.cs:569-571`). Were the public offset to follow the display, the first frame of a
glide would move nothing and every one of those handlers would report the wheel unhandled, and the
turn would fall through to an ancestor. `ScrollAnchor` reads the same public offsets to decide
whether the panel was at its end (`ScrollAnchor.cs:68`, `:75`), and the end it cares about is the
target.

The alternative - make the public property the displayed one and add a separate target - was
rejected for that reason. It reads better in an animation-oriented world and breaks every existing
before/after comparison, including tests that pin them.

**D2. The seam speaks in content space; `ScrollBars` speaks in the container's own space.** The
interface below reports and accepts offsets in the space the container's existing public
`ScrollTo`/`HorizontalOffset` already use: content space for `Panel` (divided by `ScaleFactor`,
`Panel.cs:601`), raw pixels for `VirtualList` (`:266`) and for the text box (`TextBoxMultiline.cs:158`).
`Panel` converts on the way in and on the way out - multiplying by `ScaleFactor` to write a
displayed position (`:603`) and dividing to report one (`:601`) - because that is where its
children, its anchors and its wheel already live.

Expressing the seam in panel space instead would have made the animation's distances match the
pixel grid on a zoomed panel and mismatch nothing on the other two - at the price of a second unit
in the public surface, and of `VirtualList` and `TextBox` needing a conversion whose factor is
always one. Content space is one meaning for all three; the cost is that a `ScaleFactor = 2` panel
glides twice as far on screen for the same content distance, which is what its offsets already
mean and what its wheel already does (`Panel.cs:693`).

The space must not be left implicit anywhere in the implementation: every member added by D3
that names an offset documents which space it is in.

**D3. The seam is a public interface implemented by the three containers, not a member on
`Control`.** The feature is a separate assembly, so an `internal` accessor is not reachable and the
seam has to be public. Putting it on `Control` would be the wrong place twice over: `Control` is the
one type every application retains, so a field or a virtual for scrolling on it is paid by every
control in every application (the argument [FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) §5.1
makes about fields on retained types), and the overwhelming majority of controls cannot scroll at
all.

```csharp
namespace Kolvir;

/// <summary>A container whose painted scroll position can lag the one it was asked for.</summary>
public interface IScrollHost
{
    /// <summary>The causes this container treats as its user scrolling. Empty when it has none.</summary>
    ScrollCause UserScrollCauses { get; }

    float HorizontalOffset { get; }          // assigned, content space
    float VerticalOffset { get; }
    float DisplayHorizontalOffset { get; }   // displayed, content space
    float DisplayVerticalOffset { get; }

    void ScrollTo(float horizontalOffset, float verticalOffset, ScrollCause cause);
    void SetDisplayOffset(float horizontalOffset, float verticalOffset);
    void ReleaseDisplay();

    IDisposable AddScrollRequestedHandler(Func<ScrollRequest, bool> handler);
    void RemoveScrollRequestedHandler(Func<ScrollRequest, bool> handler);
}
```

`Panel` and `VirtualList` gain a public `ScrollTo(float, float, ScrollCause)` overload implemented
by the interface; the existing two-argument overload forwards with `ScrollCause.Programmatic`, so
nothing that exists changes shape. A public overload is deliberate: an application with its own
wheel handling can pass `ScrollCause.Wheel` and get the same glide the container's own wheel gets,
without a second API to learn. `TextBox` implements the interface explicitly, forwarding to
`ITextBoxMultiline` (`Multiline/TextBoxViewport.cs:47`), whose members already take the text box and
its viewport - and answers `UserScrollCauses = None` while `Multiline` is off
(`Controls/TextBox.cs:107`), so a single-line box is not a scroll host in any observable way.

The alternative was a virtual on `Control` - one override per container, dispatched through the
same `GetChildOffset` that already exists. It lost on retained size and on fit: `GetChildOffset`
answers a framework question about painting, and overloading it to also own a two-position scroll
model would make every control's coordinate mapping go through a member that means something else.

**D4. Core names the causes; each container declares which of its own causes count as user
scrolling.** `ScrollCause` and `UserScrollCauses` live in `Kolvir` because a container has to be
able to answer them without the feature. Core attaches no policy to the answer: it does not know
what "user scrolling" is for, and it never refuses a request on account of it.

The alternative - the feature holding a table of container types and their animatable causes -
would put the text box's "my keys are the caret moving" knowledge in the wrong assembly, and a
container added later would silently not animate until somebody remembered. It would also require
the feature to name types it otherwise only sees through the interface, which is precisely the
coupling rung 3 exists to avoid ([FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) §4).

## 3. The cause

**D5. Every scroll says what prompted it, through a flags enum.**

```csharp
[Flags]
public enum ScrollCause
{
    None = 0,
    Programmatic = 1,   // an application call: the default of every two-argument ScrollTo
    Wheel = 2,
    Key = 4,            // a key that scrolls the view as a view
    Caret = 8,          // a scroll that exists to keep a caret or a selection on screen
    Thumb = 16,         // the user dragging a scrollbar
    Explicit = 32,      // a caller that asked for the movement itself; containers never produce it
}
```

and a request struct that carries it with the already-clamped target:

```csharp
public readonly struct ScrollRequest
{
    public ScrollCause Cause { get; }
    public float HorizontalOffset { get; }   // assigned target, content space
    public float VerticalOffset { get; }
}
```

The declaration is one flags value per container, and it is the whole of the policy core carries:

| Container | `UserScrollCauses` | Why |
| --- | --- | --- |
| `Panel` / `StackPanel` | `Wheel` | The wheel is the only scroll path it has |
| `VirtualList` / `ListBox` | `Wheel \| Key` | The keys move the lead row and then scroll it into view |
| `TextBoxMultiline` | `Wheel` | Every other scroll it makes is the caret's |

Every call site, and the cause it passes:

| Call site | Cause |
| --- | --- |
| `Panel.OnMouseWheel` (`Panel.cs:677-704`) | `Wheel` on both axes |
| `Panel.ScrollControlIntoView` (`:411`) | `Programmatic` |
| `Panel.ScrollTo`/`ScrollBy` (`:426`, `:441`) | `Programmatic` |
| `VirtualList.OnMouseWheel` (`VirtualList.cs:870-897`) | `Wheel` |
| `VirtualList.OnKeyDown` → `MoveLead`/`MoveLeadTo` → `EnsureVisible` (`:903`, `:1406`, `:1417`) | `Key`, threaded as a parameter, not a field |
| `VirtualList.MoveLeadTo` from type-ahead (`:1006`) | `Key` |
| `VirtualList.EnsureVisible` public, and from pointer selection (`:1403`, `:1224`, `:1236`) | `Programmatic` |
| `VirtualList.TopIndex` setter (`:202`) | `Programmatic` - an assignment, and the animated assignment is D14's |
| `TextBoxMultiline.OnMouseWheel` (`TextBoxMultiline.cs:570`) | `Wheel` |
| `TextBoxMultiline.EnsureCaretVisible` (`:624`), and the caret-following in the control (`TextBox.cs:1519-1523`) | `Caret` |
| `TextBoxMultiline.MoveByPage` (`:1011`) | `Caret` - the view moves because the caret did |
| `TextBoxMultiline.OnTextChanged` (`:594`), `ClampScroll` (`:636`), `ScrollTo` (`:645`) | `Programmatic` |
| `TextBox` word-wrap toggle (`TextBoxMultiline.cs:137`) | `Programmatic` |
| `TextBoxUndoFeature` restoring a recorded position (`Undo/TextBoxUndoFeature.cs:496`) | `Programmatic` |
| `ScrollBars.OnBarScrolled` (`ScrollBars.cs:700`) | `Thumb` |
| `ScrollAnchor.Restore` (`ScrollAnchor.cs:75`, `:140`) | `Programmatic` - it calls the public `ScrollTo` |

The subtle one is the text box. It must not claim a `Key` cause for the movement that follows the
caret, because that would be a lie and would make it animatable by the same rule as a list; and it
must not claim `Wheel` either. It reports `Caret`, and `Caret` is not in its `UserScrollCauses`, so
no policy anywhere has to special-case the text box. Its `PageUp`/`PageDown` are the same shape: the
key moved the caret a page, and the explicit `ScrollBy` at `:1011` exists only to keep the caret's
row, so it is `Caret` too. Its keyboard scrolling therefore stays instant because it declares that
it has no keyboard scrolling - which is true of the view and honest about the input.

The rejected alternative was an enum without `Caret`: text-box keyboard scrolling would have to be
reported as `Key` and the text box's declaration would then have to exclude `Key` while the list's
includes it, which leaves no difference between the two containers that a reader can state.

`Explicit` exists for D14 and is never produced by a container: it is the cause a caller gives when
the movement *is* the request.

**D6. Core raises the request for every cause and applies no filter.** The gate is the feature's:
it takes a request over when `cause` is `Explicit`, or when `cause` is one of the host's
`UserScrollCauses`. Core calling the handler for `Programmatic` too is what makes "a `ScrollTo`
arrives mid-flight" work without a second notification path: the feature sees it, declines it, and
the decline is the cancel.

## 4. The handover

**D7. `ScrollTo` raises the request after it clamps the assigned offset and before it moves the
display; the handler's return value says whether it has taken the display.** Exactly the shape
`Expander` uses ([Expander.cs](src/core/Kolvir/Controls/Expander.cs) `:147`, `:161-166`, and
`ExpanderAnimationState.cs:83-99` - the handler assigns the value the fold already has, which is what
counts as taking the transition over), adapted to a call that has to report a decision:

1. `ScrollTo` clamps the target against the current range (`ScrollBars.cs:333-337`) and returns
   early if nothing would move (`:342-344`) - unless the display is owned, where the request is
   raised anyway, because `ScrollTo` is exact and asking for the offset already assigned is how a
   caller cancels a motion on its way to it.
2. It assigns `_horizontalOffset`/`_verticalOffset`.
3. It invokes the single subscribed handler, if any, with the cause and the assigned target.
4. **`true`** means: *the displayed position is mine.* The assigned offset has moved and the
   container has accepted it; `ChildOffset` does not move, nothing repaints, and no layout
   notification is raised until the feature writes a displayed position or releases it. The
   container marks the display as owned.
5. **`false`, or no handler**, means: behave exactly as today - set the displayed pair to the
   assigned pair, recompute `_childOffset`, place the bars, invalidate and notify.

With no subscriber this is a null test on one field and nothing else: no delegate is built, no
request value is materialised, and nothing is allocated. That is the guarantee the whole design
turns on - an application that never references the package keeps exactly today's code path through
`ScrollTo`, one comparison longer.

The frames then arrive through `SetDisplayOffset`, which writes the displayed pair, recomputes
`_childOffset`, places the bars, and invalidates and notifies - the same tail as `ScrollTo`, so a
glide is, per frame, exactly what one instant scroll does today (`ScrollBars.cs:480-485`).

There is **one** subscriber, and the last one installed wins, in the same way the library's other
hand-over handler pairs resolve. That is deliberate: a multi-subscriber delegate would have no
single answer to "did anybody take it", and the feature's own state is the only thing that should
ever be in this position.

**D8. Releasing, declining and snapping.** `ReleaseDisplay` clears the owned flag and snaps the
displayed pair to the assigned pair. A request that the handler declines *while the display is
owned* is a cancel: the container reclaims the display and snaps in the same call, so a `ScrollTo`
mid-glide cannot leave the paint behind the target. A request the handler accepts while the display
is owned is a retarget: the container does not move the display, and the feature re-eases from the
displayed pair it can read (`DisplayHorizontalOffset`).

The snap is exact, and it is the one write that is not deduped. `SetDisplayOffset`'s hundredth of a
pixel (`ScrollBars.cs:466`) is a *frame* dedup: two frames that close are the same frame and the
second is a repaint for nothing. A snap is not a scroll - after it there is no next frame to correct
it - so `SnapDisplay` (`:377`) compares the displayed pair with the assigned one for equality and
writes `_horizontalOffset`/`_verticalOffset` directly, which is also what moves the tail that
raises the layout-completed notification (`MoveDisplay` → `NotifyScrolled`). Two consequences are
the rule, not a tolerance: **after a glide settles the displayed pair equals the assigned pair
bit-for-bit**, and **the settle raises exactly one layout-completed notification** whenever that
write moved anything - and none when the last frame had already landed exactly, so nothing moved
twice. The motion's last frame may be deduped as unchanged; that is intended, and the snap - not the
frame - is what announces the landing.

**D9. No takeover happens inside a layout pass.** While `_layingOut` is set
(`ScrollBars.cs:218`), `ScrollTo` does not invoke the handler and snaps as today. That is what
keeps `ScrollAnchor` correct without teaching the anchor anything: its `Restore` runs inside
`Layout`'s `settled` callback (`:296`) and calls the public `ScrollTo`, so it lands on the assigned
position and the display follows, and prepending content to a bottom-pinned log does not glide.

The same rule covers the plain clamp at the end of `Layout` (`:298-304`): there is no request to
raise there, so after clamping the assigned pair the container clamps the displayed pair into the
new range as well. A glide whose content shrank is clamped to what exists; the feature's last frame
lands on the assigned value and the difference never becomes visible as content painted outside the
extent.

## 5. Reconciliation

**D10. Every way an animation can be interrupted ends in a defined place, and none of them leaves
the display owned.**

| Event mid-flight | What happens |
| --- | --- |
| Another wheel or key scroll | The container assigns the new target and calls the handler; the feature takes it and eases from the **displayed** pair to the new target, restarting the clock. Reason: a second detent 16 ms later must continue the motion, not start a fold from the target it has not reached. Being a new request, it reads the defaults in force now (D13) even when the motion it replaces began under an older set - which is also the only reading that does not make the state remember which options each earlier detent was built from. |
| `ScrollTo` (including `ScrollBy`, `EnsureVisible`, `TopIndex`) | The handler declines, the container reclaims the display and snaps to the new target. `ScrollTo` is exact by premise, so it wins over a glide in flight. |
| A thumb drag | `Thumb` reaches `OnBarScrolled` → `ScrollTo` → declined → snap. From then on the drag is instant, frame by frame, and the thumb is not fighting an animation. |
| A layout pass clamps the range | No request is raised (D9). The assigned pair is clamped, the displayed pair is clamped in the same pass; the feature's remaining frames write values the container clamps again, so nothing paints outside the new extent; the last frame writes the assigned value and the display lands exactly on it. The cost is a glide that reaches its clamped end before its duration is up, bounded by one duration, in a corner case. |
| Content grows | Nothing. The range grows, the assigned target does not move, the glide continues. |
| Content shrinks | The clamp above. |
| The glide finishes | The timeline applies its last value, which may be the frame the dedup drops, and the finished handler calls `ReleaseDisplay`. That snap is exact (D8): it writes the assigned pair and raises the settle's layout-completed notification, so a glide that never quite reached its target in a frame still ends on it. |
| The target changes without a request (a second layout pass, a clamp) | The glide is clamped and settles on the assigned value when its own frames run out; the feature reads the assigned pair at settle rather than holding a stale target. |
| The host is disposed mid-flight | The state subscribes to `Control.AddDisposingHandler` (`Core/Control.cs:603`) and stops, releasing the display. Without that the animation's closure would keep a disposed control alive until its duration elapsed - the one thing the weak-table design is supposed to avoid. |
| The defaults are replaced (`ScrollAnimationDefaults.Options = …`) | Nothing moves. The glide in flight finishes on the duration and easing it was created with; the new values apply from the next request onward - including a retarget of the same motion, which is a new request (above) - on every control that inherits them. Reason: the options are read once, when a glide starts, and never per frame (D13), and the alternative is a glide that changes speed because an unrelated settings page was saved. The package already treats a mid-flight curve change this way: `GAUGE.md:636`, "affects the next transition, not the current one". |

The alternative for a mid-flight `ScrollTo` was to let it land on the target ignoring the glide -
i.e. to keep animating toward the old target and then jump. It lost because "`ScrollTo` stays exact
and instant" is a premise, and because the two callers that matter mid-glide (`EnsureVisible` after a
selection change, an anchor inside a layout pass) need the paint to agree with the target before the
next frame.

## 6. The thumb

**D11. The bars follow the displayed position.** `PlaceBars` (`ScrollBars.cs:630`, `:651`) used to
receive `_verticalOffset`/`_horizontalOffset`; it passes the displayed pair instead. A thumb that
sat at the target while the content glided would be showing a position the content is not at, which
is visible on any long glide and is the one thing a scrollbar is for.

The cost is one `PlaceBars` per frame, and it is not free: `PlaceBar` sets the arranged bounds,
`Minimum`, `Maximum`, `LargeChange`, `SmallChange`, `Value`, `Visible` and `Enabled` on each visible
bar (`:651-697`), and `ScrollBar.SetValue` early-outs only when the value is unchanged to within
0.001 px (`ScrollBar.cs:482`). On a 200 ms glide at 60 Hz that is twelve calls over two bars. There
is no layout in it and no feedback loop - the barrier is the `userInitiated: false` path of D1's
last bullet - so the cost is bounded and it is counted as part of the frame in §9 rather than
eliminated.

## 7. The `VirtualList` audit

**D12. Four reads of the helper's vertical offset move to the displayed value; every other read
stays on the assigned one, including the fifth that already reads the displayed value today.** This
is the largest single piece of core work and it is pinned here so it cannot be decided by accident
later.

| Read | File:line | Reads | Why |
| --- | --- | --- | --- |
| `GetItemRect` | `VirtualList.cs:424` | **displayed** | The rectangle a row is painted at and hit tested at |
| `IndexFromPoint` | `:448` | **displayed** | The row under the pointer is the row the user sees |
| `TopIndex` getter | `:201` | **displayed** | It reports the first row at the top of the viewport |
| `VisibleRows` | `:1129` | **displayed** | The paint loop's range |
| `GetChildOffset` | `:721` | nothing changes | It already returns `ChildOffset`, which D1 makes the displayed value |
| `VerticalOffset`/`HorizontalOffset` | `:266`, `:269` | assigned | The public contract, and the wheel's before/after comparison |
| `EnsureVisible` | `:470-482` | assigned | It computes the target in content coordinates (`index * ItemHeight`) and scrolls to it |
| Wheel before/after, `TopIndex` setter, `ScrollTo`/`ScrollBy` | `:885-895`, `:202`, `:485`, `:500` | assigned | Targets, not geometry |
| `PageSize`, `RowsRect`, `ViewportRect`, `ClipInvalidate` | `:1086`, `:293`, `:287`, `:1014` | viewport only | The viewport does not move when content does |

One consequence is worth stating because it is the kind of thing a pixel test will catch and a
thought will not: during a glide the first visible row is a **fractional** one, so `VisibleRows`
paints one row more than a settled position with the same scroll would, the rows are offset by a
fraction of a row, and a row that appears from the bottom is a new paint rather than a moved one.
That is the correct behaviour for a glide and it means the list repaints its whole viewport every
frame; partial invalidation does not help a list that is genuinely moving.

The alternative - let the list keep reading the assigned offset and repaint only when it changes -
is cheaper and wrong: the rows would jump one frame late, in whole-row steps, which is exactly the
stepping the feature exists to remove.

## 8. The feature

**D13. `ScrollAnimationOptions` is an immutable record, and the application-wide defaults live in a
`ScrollAnimationDefaults` service that both holds them and lets an application replace them.** The
two are one design rather than two. An immutable settings object cannot be edited in place, so the
only way to change one is to replace it whole: an application reads one complete, consistent set of
values, and a glide is never handed a duration from one set and an easing from another. The service
is what makes the replacement possible, and it is also the thing an application types to read the
values that are in force.

```csharp
namespace Kolvir.Feature.Animations;

/// <summary>How scrolling is animated: one complete set of values, replaced rather than edited.</summary>
public sealed record ScrollAnimationOptions
{
    /// <summary>Zero, which means every scroll is instant. The type ships no opinion about 200 ms.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Never null: a linear glide is written as Easing.Linear.</summary>
    public Func<double, double> Easing { get; init; } =
        Kolvir.Feature.Animations.Easing.EaseOutCubic;   // qualified: the property shadows the type
}

/// <summary>The defaults in force, and the way an application replaces them while it runs.</summary>
public sealed class ScrollAnimationDefaults
{
    public ScrollAnimationDefaults(ScrollAnimationOptions options);

    /// <summary>The defaults in force. Never null; assigning replaces the whole set at once.</summary>
    public ScrollAnimationOptions Options { get; set; }
}
```

**A record, not a class with `init` properties.** `with` is the point:
`defaults.Options = defaults.Options with { Duration = TimeSpan.FromMilliseconds(120) }` is the
"change one field" this design is built on, and a class with `init` properties has no `with` at all -
the same edit becomes an object initializer that repeats every other value, and a repeated default is
how an options type drifts from the one it was copied from. The generated `Equals`, `ToString` and
copy constructor are a few hundred bytes of IL in a package only an application that references it
carries, and nothing per instance: no generated member runs on a glide or a frame.

**A settable property holding the whole object, not two settable values on the service.** Two values
would put the half-applied state back at the service: a writer that sets `Duration` and then `Easing`
leaves an interval in which the pair is mixed, and a glide started inside that interval gets exactly
what the immutability was meant to prevent. It would also reduce the options type to a DTO the
service copies from, so "change one field" would still need a whole object to start from. One
property is one atomic reference write, and the smallest surface that answers both questions - what
is in force, and how to replace it.

`Duration` starts at zero and `Easing` starts at `EaseOutCubic`, deliberately asymmetrically. A zero
duration makes the curve irrelevant, so the only application that reads `Easing` is one that has
chosen a duration, and it deserves the curve the package recommends. The app-wide zero is a
compatibility rule (below), not an opinion about feel.

**Why this departs from the house options object.** The pattern these packages use is a mutable
options instance registered as a singleton and read live -
`src/features/Kolvir.Feature.AssetLoading.Http/common/HttpAssetLoaderOptions.cs:43`, registered at
`HttpAssetLoadingServiceCollectionExtensions.cs:107` - and the difference here is what the values are
for. Each of that object's values is read independently at the moment it is used, so a limit edited
in place applies to the next decision and nothing in flight is mid-way through it. A glide reads its
values together and then applies them for a third of a second, so an edit in place would be visible
halfway through the thing it describes. Immutability plus a service that swaps the whole set is the
same idea as that object, with the read made atomic.

`AddAnimations()` keeps its signature and its meaning
(`common/AnimationsServiceCollectionExtensions.cs:50`): it registers the clock, a
`ScrollAnimationDefaults` holding the type's own values and the bootstrap of D16, so an application
that called it before this feature existed goes on scrolling instantly. The overload registers the
application's set instead:

```csharp
services.AddAnimations(new ScrollAnimationOptions { Duration = TimeSpan.FromMilliseconds(200) });
```

```csharp
// Later, on the UI thread. `with` copies, so the running glide is never edited underneath.
var defaults = Application.Current?.Services.GetRequiredService<ScrollAnimationDefaults>();
if (defaults is not null)
{
    defaults.Options = defaults.Options with { Duration = TimeSpan.FromMilliseconds(120) };
}
```

Both registrations are `TryAddSingleton`, so **a second `AddAnimations` call is a no-op**: the first
call decides the service and every later one leaves it in place. Nothing throws either - a second
call is a composition accident, two libraries each opting in, rather than an error, and turning it
into a startup failure would make the outcome depend on what order two unrelated packages ran in.
The claim this section leaned on before the service existed - "a repeated call is harmless because
everything is `TryAdd`" - is therefore repaired rather than withdrawn: the registration is still
idempotent, and "the first call decides" now carries all the way through to the service it registers.

That rule has a trap, and it is worth naming because it is the shape the service exists to prevent:
an application that calls `AddAnimations()` and then `AddAnimations(options)` keeps the first
registration, so its options are discarded and it goes on scrolling instantly - silently, because
nothing throws. After registration the service is the **only** way to change the settings: an
application that wants a duration it did not register assigns `Options` rather than calling in a
second time. The two rules explain each other - the registration decides once, and every later change
goes through the same object the registration produced. An application that wants the handle without
resolving it registers the service itself before calling in, which `TryAdd` leaves alone.

`Options` is UI-thread only, like the rest of the feature, and rejects null. **It is read once, when
a glide starts, and never per frame.** That is the rule rather than a description of the code: a
frame loop that resolved the defaults and then eased toward the target would look cheaper, and it
would also let a glide change speed because an unrelated settings page was saved. Reading at the
start is what makes a replacement atomic with respect to the animation - the whole set in force at
the moment the request arrived is the set that animation uses until it ends - and it is the rule a
future edit must not break by hoisting the resolve into the frame loop. A per-control member that
inherits resolves its half at the same moment and in the same way, so writing `defaults.Options` from
a settings page changes what happens from the next request onward, on every control that has not
overridden it.

The alternative - make `AddAnimations()` turn smooth scrolling on with a non-zero default - lost
because `AddAnimations()` is already the opt-in for expanding sections, toasts and overlays, and an
application that called it for a fold would have its scrolling change under it on a package update.
"An application that did not ask for a feature gets today's behaviour" is the rule the package
already states for itself (`ExpanderAnimationExtensions` remarks), and a default of zero is how that
rule survives a feature that wants to be on by default.

The 200 ms and `EaseOutCubic` (`common/Easing.cs:54`) are a feel decision, not a measured one.
Ease-out is right because a scroll is always an arrival, and overshoot is not wanted; 200 ms is long
enough for one detent to read as motion and short enough that a held wheel does not trail the input
by more than a fifth of a second. Both are one constant each in the call an application makes, and
§11 says where they are judged.

**D14. Per-control members are extension members on `Control`, with null meaning inherit and zero
meaning instant.**

```csharp
namespace Kolvir.Feature.Animations;

public static class ScrollAnimationExtensions
{
    extension(Control control)
    {
        public TimeSpan? ScrollDuration { get; set; }          // null = the application's
        public Func<double, double>? ScrollEasing { get; set; } // null = the application's
        public bool IsScrollAnimating { get; }
        public SKPoint AnimatedScrollOffset { get; set; }       // x = horizontal, y = vertical
    }

    public static void ScrollToAnimated(this Control control, float horizontal, float vertical);
    public static void ScrollByAnimated(this Control control, float horizontalDelta, float verticalDelta);
}
```

The two halves interact by precedence, and only in that direction: a per-control value wins over
the application's, and a per-control `null` is the only way to say "whatever the application says".
`TimeSpan.Zero` is a value, not an absence, so `ScrollDuration = TimeSpan.Zero` on one panel makes
that panel instant in an application whose default is 200 ms, and setting it on a control whose
application default is zero is what makes that one control animate. That distinction is the whole
reason the property is nullable; a non-nullable duration would have needed a separate
`IsInheriting` flag.

The inherited half is resolved when a glide starts, from the `ScrollAnimationDefaults` the
application resolved (D13), not when the property is assigned. A control that has overridden nothing
therefore follows the application's defaults from one glide to the next, and one that has overridden
either value never reads them again.

`AnimatedScrollOffset` is the settable whole-position the premise asks for: the getter reports the
assigned pair - the same numbers `Panel.VerticalOffset` and its siblings report - and the setter is
`ScrollToAnimated`. The methods mirror `ScrollTo`/`ScrollBy` by name because that is what they are -
the same call, asked for as movement:
`ScrollToAnimated` is `host.ScrollTo(x, y, ScrollCause.Explicit)` and `ScrollByAnimated` adds the
deltas to the assigned pair first, exactly as `ScrollBy` does (`ScrollBars.cs:509-510`). `Explicit` is
taken by the feature whatever the container's `UserScrollCauses` says, because the caller asked for
the movement rather than for an input path.

These members are on `Control` because the premise asks for per-control parameters, and they never
throw on a control that cannot scroll: assigning a duration stores it, `IsScrollAnimating` is false,
the animated methods return without doing anything, and setting `AnimatedScrollOffset` does nothing.
The package's own precedent is `ControlEffectiveInViewExtensions`, whose whole surface answers
"false" for a control with no host rather than failing.

**Where it is documented.** The two places, both owed and both paid by the same change that added
the members: a paragraph in `### Scrolling` (`DEVELOPER-GUIDE.md:1102`) saying that a scroll is
instant unless the application asked for a duration, naming `ScrollDuration`, `ScrollEasing` and
`AnimatedScrollOffset` and the `ScrollAnimationDefaults` service; and a row in the table of extension
members (`:4981`, `| Control | Extension member | What it drives |`) recording that the per-control
members move the displayed position while `HorizontalOffset` and `VerticalOffset` keep reporting the
target. Both were checked against the line numbers at the head the members landed on rather than
copied from this note.

**D15. With no scheduler, or without the package, everything snaps.** The state asks
`AnimationScheduler.FindRegistered()` before it starts anything (`common/AnimationScheduler.cs:145`),
exactly as `ExpanderAnimationState` does (`ExpanderAnimationState.cs:104-108`). `AddAnimations()`
registers the defaults service in both of its forms, so no clock implies no defaults and the snap
path never looks for one: the handler declines, the container snaps, and the application behaves as
it does today - never a control left frozen between two positions waiting for a clock that will not
arrive. An application that does not reference the package has no handler at all, so core takes the
`true/false` default of D7 with no work beyond one null check.

**D16. The feature installs itself at the host's input boundary, because nothing else knows a
container exists.** Every decision above assumes a handler is on the container when a scroll it
should animate happens. Nothing in core enumerates containers, and the feature cannot either: it
sees `Panel`, `VirtualList` and `TextBox` only through `IScrollHost`, and every container an
application creates appears long after the application started. The neighbouring features are no
precedent - `ControlEffectiveInViewExtensions` and `ImageSourceLoadingState` both attach on use,
because their whole surface is the application asking a question, while scrolling has a default
path that must animate when the application configured the application-wide duration and touched
nothing per control.

So the feature pushes, at the one point where a scroll that has a user behind it is already coming
through: the routed input path.

`AddAnimations` registers `ScrollAnimationBootstrap` as an `IApplicationHook`
(`common/ScrollAnimationBootstrap.cs:67`). At `ApplicationPhase.Creating` it subscribes to the
static `UiHost.AddLayoutCompletedHandler` (`:86`, `:110`), and on the first completed pass of a host
it puts one capture handler on that host's `UiHost.Root` (`:169-178`), re-anchoring it if the
application replaces the root. That handler runs while the event travels root-first, before any
container on the route handles it: on a wheel turn or a key press it walks up from
`InputEventArgs.Target` to the root, and for each node that is an `IScrollHost` claiming that cause -
`Wheel` for a turn, `Key` for a press - it ensures the state is there and its request handler is
installed (`:138`, `common/ScrollAnimationState.cs:95`). The container's own handling of the *same*
event then raises the request, so the very first turn glides, and there is no special case for the
text box: its declaration says it claims no keys, so a caret follow never attaches anything
(`common/ScrollAnimationState.cs:152`).

Why this shape rather than the two obvious alternatives. **A tree walk on every layout pass** finds
the containers without any core change, and pays for the whole tree on every pass - and again on
every frame of a glide, because a scroll is a pass - to look for what has not changed. **A static
install point in core**, a hook `ScrollBars` consults before raising a request, is the cheapest
possible mechanism and would cost one static field and one null test; it lost because the cost
policy says a rung-3 feature "gets no friend access" ([FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md)
§5.3), so the hook would have to be public, and this design will not grow core's public surface - or
its always-retained code - for a feature core must not name. The input boundary is already public,
already every user's scroll, and already on the path of nothing else.

What it costs is D16's whole price, and it is in §9 as well: one subscription per application, one
anchor per host, one capture handler per root - the delegate is the bootstrap's, so no allocation
per root beyond the handler list entry the root already keeps - one weak-table lookup and two
reference comparisons per completed pass per host, and a parent-chain walk per wheel turn or key
press that allocates nothing. **Nothing is allocated for a container that never receives one of
those events and is never asked to animate:** no state object, no handler, no entry in the weak
table. A state is created when a glide is actually possible - a duration that is not zero and a
registered clock - so an application that opts in with the zero duration attaches nothing at all
while it scrolls exactly as it does today.

**Several applications in one process.** `Application` is one per process, and the tests create
several in sequence, so the static layout event is where a dead application could observe the next
one's window. Two rules stop it: the subscription is removed at `ApplicationPhase.Disposed`, and the
handler compares `Application.Current` with the application it was created for before it does
anything. The attach gate reads the bootstrap's own defaults service rather than whatever is
current, and the values a glide inherits are the running application's - the same object, because
the guard is what makes the only application that can be reached the one the bootstrap belongs to.
A second application is therefore never left running the first one's values, whether or not the
first was disposed.

**What it does not reach, stated rather than implied.** The anchor is the host's root, so a control
tree in an overlay layer - a popup drawn inside a window rather than given a host of its own - is not
on a wheel's route and is not bootstrapped. It can still animate through `ScrollToAnimated` and
`ScrollByAnimated`, which take the control in hand, and `ScrollDuration` set on it makes the next
wheel after any bootstrap attaches. `MenuView` remains out of scope for the reason §12 gives.
Keyboard scrolling reaches a panel as soon as §12's control decision gives a panel one: the panel
would then claim `Key` and the bootstrap would attach it with no change to this mechanism.

**The test that pins it.** An application configures a non-zero default, touches no per-control
member at all, and a wheel turn on a `Panel` glides to its target and lands exactly on it
(`tests/features/Kolvir.Feature.Animations.Tests/ScrollAnimationTests.cs`,
`TheBootstrapGlidesWithNoPerControlMemberTouched`). Removing the bootstrap registration makes it
fail on the first assertion, which is what makes it a test of the mechanism rather than of the
glide; a list's `End` key and a text box's wheel are pinned the same way, and a text box's caret
follow the other way round.

## 9. Cost

The animation is **rung 3** of [FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) §4 - it is already a
separate package, and this adds no new package and no reference from core to it.

The seam is **rung 1**, and the claim that carries it is narrow: **core adds no member to an
always-retained type.** `Control`, `UiHost`, `Application` and the backends are untouched - no
field, no virtual, no interface. The interface is implemented by the three containers, which is the
second of the three exceptions the policy names in §5.5: *"Use an interface the control implements,
never a virtual on the base class: a virtual or override on a retained type is kept for every
application, while an interface is only retained by the controls that implement it"*
(`FEATURE-COST-POLICY.md:499`). It is the same shape `ScrollBar` and the scrolling half of `Panel`
already took.

What the containers pay is per instance, and only where there is something to scroll:

| Added | Where | Size |
| --- | --- | --- |
| `_displayHorizontal`, `_displayVertical` | `ScrollBars` | 8 bytes |
| `_displayOwned` | `ScrollBars` | 1 byte, absorbed by padding |
| `_scrollRequested` (`Func<ScrollRequest, bool>?`) | `ScrollBars` | 8 bytes |
| Interface implementation | `Panel`, `VirtualList`, `TextBox` | one interface map entry and slot per member; no fields |

That is about 24 bytes per scrolling container instance, not per control, and it is the exception
the policy has already taken for scrolling. `FEATURE-COST-POLICY.md:1125` works scrolling as the
rung-1 example and states both halves of the claim: the fixture "publishes at 3,070,976 bytes with
them in the tree - the same number as before they existed" (`:1126-1127`), and the one
always-retained member, `Control.GetChildOffset`, is there "because a scrolling container has to tell
the framework where it painted its children; that is the exception section 9 asks a feature to
state" (`:1129-1131`). The 24 bytes are that exception for the same reason: a container cannot offer
a position that lags the one it was asked for - which is all a glide is - without keeping a second
pair and a way to be told which one is meant. An application that never constructs a scrolling
container pays none of it; one that does pays 24 bytes per container and could not have a divisible
scroll position without them. `ScrollCause`, `ScrollRequest` and `IScrollHost` are reached only
through a container, so they are trimmed with one.

**What the fixture can and cannot show.** `Kolvir.Minimal` at this head is one window holding one
`Label` (`src/demo/Kolvir.Minimal/Program.cs:39`) - no panel, no list, no text box - so it constructs
no scrolling container and nothing behind this seam is reachable from it. Its number is therefore a
check that no new work became always-retained, not evidence that the per-container cost is nothing.
The policy says the same of the scrolling code behind `GetChildOffset` - "the fixture has no panel,
so what the number actually covers is the retained virtual, not the scrolling code behind it"
(`:1132-1133`) - and the fixture has not gained a scrolling container since that was written.

Measured by the policy's §8 command on `win-x64` (`PublishAot`, `-p:EmbedSkiaSharpNative=false`),
both build roots the same length and `git clean -xdf` before each, from the commit that added the
feature:

| Fixture | Executable | Delta |
| --- | --- | --- |
| No reference to the package | 3,985,920 | - |
| Referenced, never opted in | 3,985,920 | 0, below the 512-byte resolution |
| Referenced and `AddAnimations(duration)` | 4,030,976 | +45,056 (44 KB, +1.13%) |

The middle row is the number that answers "does merely referencing the package cost anything": it
does not, at this method's resolution, because the trimmer drops every type only the package names.
The last row is what an application that wants animated scrolling pays, and it is the scheduler, the
defaults service, the bootstrap and the state - not the per-container path, which the fixture cannot
construct. `-p:TrimmerSingleWarn=false` reports no IL2xxx/IL3xxx warnings for the new code.

On the feature's side, subscribing allocates one state object and one delegate per host that ever
animates, and a frame allocates nothing beyond what `Invalidate` and `PlaceBars` already do. That is
the same shape as `ExpanderAnimationState`, whose delegate is built once when the fold first runs.
The one other allocation is the `ScrollAnimationDefaults` service, one object per application,
registered by the same `AddAnimations()` call that already registers a scheduler and a
`TimeProvider`.

D16 adds four costs the paragraph above does not cover, all of them once per application or per
window rather than per control or per frame: one subscription to the static layout-completed event,
one `HostAnchor` per `UiHost` that completes a pass, one capture handler per host's root control -
the delegate is the bootstrap's own, so what a root keeps is one entry in the handler list it
already has - and one walk up the parent chain per wheel turn or key press, which allocates nothing
and stops at the root. The walk is the only per-event cost and it exists only while a container that
has not been attached yet is still on somebody's path to a root; an attached container answers with
a weak-table lookup.

The measurement obligations are the policy's own §8 plus one this feature adds:

1. `Kolvir.Minimal`, `PublishTrimmed` and `PublishAot`, on `win-x64` and on `linux-x64` and
   `osx-arm64` before any delta is quoted, published from build roots of equal length. It answers
   the always-retained question only, because a fixture with no scrolling container cannot carry the
   per-container bytes; those are argued above. Expected: below the 512-byte resolution of the
   method.
2. A trimmer review with `-p:TrimmerSingleWarn=false`, and a use check on the demo, which does build
   panels and a list box.
3. **The cost of a frame, which is not a publish measurement.** A glide is one `Invalidate`, one
   `PlaceBars`, and one `NotifyLayoutCompleted` per frame. `NotifyLayoutCompleted`
   (`UiHost.cs:299`) early-outs when nothing subscribed, but a subscribed `EffectiveInView` consumer
   recomputes every frame of a glide, which is a new cost that did not exist when a scroll happened
   once per detent. Neither the frame time of a `VirtualList` glide nor that recomputation has been
   measured; §11 says how.

## 10. Testing

Pinned in `tests/core/Kolvir.Tests`, alongside the existing `ScrollBarTests`,
`ScrollBarWheelTests` and `ScrollAnchorTests`:

- **The seam, unsubscribed.** With no handler, a wheel scroll, a `ScrollTo`, a thumb drag and a
  layout clamp produce byte-identical offsets, `ChildOffset` and handled flags to what they produce
  today, and raise no layout notification of their own beyond the existing ones.
- **Each cause.** One recording handler asserts the cause that arrives from: a panel wheel, a list
  wheel, a list arrow key, a list `EnsureVisible`, a list `TopIndex` assignment, a text box wheel, a
  text box page turn, a caret follow, an undo restore, a thumb drag, an anchor restore, and a
  two-argument `ScrollTo`.
- **The handover.** A handler returning `true` leaves `ChildOffset` where it was while the assigned
  offset moves; `SetDisplayOffset` then moves `ChildOffset` and the bar value together; `ReleaseDisplay`
  snaps. A handler returning `false` snaps immediately. A request refused mid-ownership snaps and
  clears the flag.
- **The settle.** A displayed pair a hundredth of a pixel short of the assigned one, released, lands
  on it *exactly* - `DisplayVerticalOffset == VerticalOffset`, not within a delta - and raises
  exactly one layout-completed notification. A second release with nothing to move raises none.
- **Layout.** A clamp and an anchor restore inside a pass both move the displayed pair with the
  assigned one and never invoke the handler.
- **The `VirtualList` audit of §7**, asserted as behaviour rather than as reads: with the displayed
  offset a row and a half behind the assigned one, `GetItemRect`, `IndexFromPoint`, `TopIndex` and a
  headless raster all describe the displayed position, while `VerticalOffset` still reports the
  assigned one. A test that only compared two floats would pass with the list reading the wrong
  field.
- **The text box.** Caret-following reports `Caret` and never `Key`; a page turn reports `Caret`;
  the wheel reports `Wheel`; a single-line box answers `UserScrollCauses == None`.

In `tests/features/Kolvir.Feature.Animations.Tests`, driven through the existing
`ManualFrameSource` harness:

- Per-frame displayed offsets under a known easing, and a last frame that lands exactly on the
  target - asserted as equality, including the frame that the dedup drops, which the settle's exact
  snap is what recovers.
- A retarget mid-flight starting from the displayed position, and the completed glide ending on the
  second target.
- `ScrollTo`, a thumb drag and a disposal each stop the glide and leave the display on the assigned
  position.
- Null inheriting the application's duration, zero meaning instant, and a per-control duration
  beating the application's in both directions.
- The defaults replaced while a glide is running: that glide keeps the duration it started with, the
  next request uses the new value, and a retarget after the change uses the new duration even though
  the motion looks continuous - asserted per frame rather than only at the end.
- A second `AddAnimations` leaving the resolved service alone, including the trap shape
  (`AddAnimations()` then `AddAnimations(options)`): the options are discarded and the duration stays
  zero, and the service's `Options` setter is what changes the values afterwards. Assigning null
  throws.
- No registered scheduler: a duration set, a wheel turned, and the view at the target on the same
  frame, with nothing running.
- `AnimatedScrollOffset` and the two methods animating exactly like the wheel path, and doing
  nothing on a control that is not an `IScrollHost`.

The bullets above are the class `ScrollAnimationTests` in that project, with D16's bootstrap test
alongside them - the one bullet this list did not have, because it is the test that decided the
mechanism rather than one the mechanism made possible.

**What a headless test cannot prove:** that 200 ms and ease-out feel like scrolling rather than like
lag, and anything about the frame actually reaching the screen, since the harness produces frames on
demand. The hardware passes have since measured the rest - the thumb following the displayed position
without a visible step, and a continuous trackpad stream's lag and convergence - and §11 records the
numbers.

## 11. Hardware

Two hardware passes have run on this work: `linux` (GTK4 4.14.5, X11, Ubuntu 24.04, a 50 Hz display
mode) and `macvm` (AppKit, macOS 27.2 build 26B123, arm64, a 1496x935 pt window at 2x, 60 Hz, .NET
10.0.403, Xcode 27.2). Both were run at the head before this layer, and both measured one defect and
the same one: a glide never landed exactly on its target. That is fixed below, and the readings that
follow are what the fix was written against.

**`linux` (X11).**

- One 48-logical-pixel detent (`UiHost.cs:17`) glided over **198.6 ms** of wall clock against the
  200 ms asked: **12 animation ticks at ~16.2 ms**, and the first painted frame arrived ~24 ms after
  the wheel. The offsets were monotonic: no overshoot, no backward step.
- It did not land bit-exactly. The settled `DisplayVerticalOffset` was **47.998** against a
  `VerticalOffset` of **48.000** - invisible, and wrong.
- The thumb equalled the displayed offset on every frame, including with the target 35.7 px away. A
  thumb drag was instant, one layout per move, and cancelled a glide in flight with nothing raised
  after the release.
- Four notches ~41-47 ms apart continued from the displayed position and converged; the worst
  last-notch-to-landing was **192.2 ms**.
- One real XTest notch into the demo moved 96 physical pixels (48 logical) in 4-6 captured steps
  (0/22/54/75/92/95/96), not as one jump. One X11 notch produced exactly **one** GTK wheel event and
  one animation, so the backend is not multiplying a detent.
- **The frame rate is the host's, not the animation's.** The full-size demo on llvmpipe presents at
  ~25-30 Hz (5-6 visible positions per glide), while an 840x520 window presents at ~55-60 Hz. Smoothness
  at full size on this host is render-limited by software rasterisation, not by the animation; the
  otherwise-smaller tick count is not a defect and must not be read as one.
- Touchpad and `Surface`-unit streams, and the double-smoothing question, **could not be tested on this
  host**: it has no touchpad, and XTest cannot emit XInput smooth scroll.

**`macvm` (AppKit).**

- Notches glided cleanly at 60 fps, and the same landing shortfall appeared: **0.0013-0.0039 px**.
- One 48 px wheel event asking for 200 ms produced **12 notified frames**, the first at +22.1 ms and
  the last at +197.7 ms reading 47.99778; `IsScrollAnimating` went false at +215.6 ms with no input and
  no disposal in between - so the finished handler reached `Settle` → `ReleaseDisplay`, and the snap's
  own deadband was what dropped it. Request to landing was **211-216 ms** in all four cases (200 ms of
  timeline plus the frame that crosses it). The shape repeated on all four containers - `Panel`
  vertical (delta 0.00222), `Panel` horizontal (0.00228), a `VirtualList` subclass (11 frames, one
  32 ms gap, delta 0.00237) and the `TextBox` wheel (0.00205) - with zero overshoot and zero backward
  steps. Twelve notifications for thirteen timeline frames is the same defect seen from the other side:
  every glide was one notification short.
- **`VirtualList` mid-glide.** At a display of 10.9920 with a 20 px item height the top row was
  genuinely partial (0.5496 rows, its rect top at -8.9920, `TopIndex` 0); at 41.4560, `TopIndex` 2.
  Row contiguity and row-height error were both **0.000000** in a real mid-glide paint: a partial top
  row, contiguous rows, no gap, no doubled row.
- **`TextBox` caret.** Forty Down presses produced 27 caret scrolls, **all instant** - scrolls while
  animating 0, display different from target 0. The wheel-only declaration needs no special case.
- **The thumb.** `bar.Value == display` at every frame of every glide (maximum error 0.000000). The
  exact call the bar's drag handler makes, `ScrollTo(0, 168, Thumb)`, put the display at 168.0000
  immediately and no later frame moved it.
- **Streams.** 12x4 px at 8 ms: lag 37.4 → 0 px, converged 207.8 ms after the last event. 40x2 px at
  16 ms: lag min 10.2 / median 12.7 / max 14.9 px, converged 215.4 ms. 5x48 px at 50 ms: lag min 33.3
  / median 56.8 / max 73.8 px, converged 210.0 ms, with zero backward steps as the target stepped
  48/96/144/192/240 under a display that kept moving smoothly.
- A real gesture into the running demo moved it visibly in steps: a 45 px three-line gesture put the
  list at 10.5, then 43, then 45 px, and a further 60 px precise stream took it to 105 px.
- **AppKit's precise deltas do double-smooth, and the cost is bounded.** A gesture trails the finger by
  ~10-15 px at normal speed and up to ~36 px during a fast flick (against a 45 px notch), converging
  ~200 ms after the last event, with no overshoot, no backward step and no oscillation. That is the
  number §12's deferred precise-scroll flag now rests on.
- A macOS wheel line is **15 px**, so a typical three-line gesture is **45 px**, not the 48 px
  `UiHost` detent the `linux` numbers quote. The two hosts' distances differ by construction; neither
  is wrong.
- **One unconfirmed performance observation, not a defect.** A sustained precise stream of 40x2 px
  mostly held 16.7 ms but dropped to 33-50 ms on two or three frames out of fifty. That is the open
  per-frame cost of §9 - one `Invalidate` + `PlaceBars` + `NotifyLayoutCompleted` per frame, plus the
  subscribed `EffectiveInView` recomputation §9 flags - seen under load. The harness's own alternative
  figure (22.8 ms average) is harness-inflated and was discarded rather than reported as a
  measurement.

**What the two passes changed in the code.** `SnapDisplay` no longer applies the frame dedup: a
release writes the assigned pair exactly when it differs at all, and raises the settle's layout
notification. The dedup stays in `SetDisplayOffset`, where a motion's frames are. The two tests that
pin it - one core, one in the animations feature - fail on the head these passes measured and pass
now. The readings above are therefore the *before*; the exact landing is verified by the tests, and a
hardware re-check of the last hundredth of a pixel is optional (§12).

**Still open, and honestly unmeasured:**

- **`linux2` (Wayland).** Untouched by either pass. GTK4 is where a high-resolution touchpad reports
  fractional deltas, so this is still the host that would exercise the double-smoothing question on
  the platform that makes it largest.
- **A real touchpad stream.** `linux` has no touchpad and XTest cannot emit XInput smooth scroll;
  `macvm` is a VM with none, so only synthesized `NSEvent` streams were driven. The macOS gesture
  figure above is the closest measurement to a real trackpad, and it was produced by synthetic events.
- **Momentum and inertia phases.** Not exercised: the VM has no trackpad, and synthetic momentum
  phases were not driven. By the law as measured - each event starts its own 200 ms ease - the
  inertia tail is unquantified, which §12 records as the reason velocity is still out of scope.
- **Screen tearing**, which cannot be observed from stills.
- **Anything above 60 Hz**, and the subjective question of whether 200 ms with ease-out *feels* like
  scrolling rather than lag, which no capture answers.
- **`mac`**, the user's own desktop, which both passes left alone for the reason the runbook gives.

## 12. Not in this version

- **`MenuView`.** Out of scope by premise; it has its own private offset (`Menus/MenuView.cs:53`)
  and its own key handling (`:743-755`), and it needs its own audit of the same kind as §7 before it
  can join.
- **A precise-scroll flag**, and with it "do not animate a stream that is already smooth". It changes
  `MouseEventArgs` and three backends, which is a core cost this design will not carry on a
  hypothesis. §11 now supplies the number it would have to be justified by - AppKit's precise deltas
  trail the finger by 10-15 px normally and up to 36 px in a fast flick, converging ~200 ms after the
  last event - and the flag is still not in this work: it is a follow-up with evidence, not part of
  this design.
- **Momentum and velocity.** A retarget restarts the clock from the displayed position with the full
  duration. There is no velocity accumulator, so a burst of wheel events trails the input by one
  duration rather than carrying any momentum. §11 measured a burst's lag and convergence, but no
  momentum phase, and deciding otherwise still needs numbers nobody has: each event, momentum included,
  would start its own 200 ms ease under the law as it stands.
- **A per-control choice of which causes animate.** `UserScrollCauses` is the container's; an
  application can make a control instant but cannot say "wheel yes, keys no". It is one flags
  property away if it is ever wanted, and it must not be added speculatively.
- **Overlay scrollbars**, which remain the later phase `FEATURE-COST-POLICY.md` §8 records.
- **Keyboard scrolling for `Panel`.** Panels stay wheel-only in this work. A panel has no keyboard
  scroll path at all today - `Panel` and `StackPanel` do not override `OnKeyDown`, and nothing above
  them scrolls a panel from the keys - so adding one is a decision about the control's behaviour
  (which keys, how far, whether the panel takes the focus itself or scrolls the focused child), and
  it belongs in its own control note. The animation inherits it for free once it exists: the panel
  would price the new cause into `UserScrollCauses` next to `Wheel`, and the glide would arrive with
  no change to the feature at all.
