# Backdrop filter - design note

Status: **nothing here is built.** This note was written after the spike that measured the behaviour it
rests on, and it records decisions taken from those measurements. The measurements, their method and
their error bars are in `dev-docs/BACKDROP-FILTER-SPIKE.md` on `spike-backdrop-filter-edges`, which is the
source for every number used here; nothing is restated from it except the numbers an implementation has
to meet.

File and line references describe `src/core/Kolvir` at `2879e5e`. Where a section is an argument rather
than a decision it says so. Section 6 is the guidance published to applications, with the XML documentation
it goes into; section 7 is the demo page that verifies the rule by hand; section 8 is what is deferred and
why; section 9 is what is genuinely open.

The whole design is one `SaveLayer` and two invalidation rules:

| | decision |
|---|---|
| API | `Control.BackdropFilter`, typed `BackdropFilter?`: an abstract description with value equality, realized per assignment; `BackdropBlur(sigma)` is the first and only subclass |
| construction | `SaveLayer(Backdrop = filter)`, created inside the control's existing clip |
| opacity | the frost does not fade: `Opacity` fades only the control's own content, and fading a frost needs the capture path (3.2) |
| padding | none - no capture, no readback, no picture, no shader |
| outward margin | 0. The frost never paints outside the control's bounds |
| inward reach | `ceil(3 sigma)`, reported by the realization |
| local invalidation | a frosted control repaints its whole client rect |
| global invalidation | damage intersecting `bounds (+) ceil(3 sigma)` repaints `damage union bounds`, iterated to a fixed point |
| cost | ~0.8 ms per 400x300 card per frame, flat in sigma, raster |

## 1. What this is, and what it is not

A backdrop filter blurs what is **behind** a control, clipped to the control's own bounds. The control's
own content - its text, its children, its border - is painted afterwards, over the frost, and is not
blurred.

That makes it a different thing from `ControlFilter`. `ControlFilter` filters the **subtree**: it puts
the control and everything inside it into a layer and hands that layer's rendering to an image filter, so
`Filter = ControlFilter.Blur(4)` blurs the control's own content, children included. A backdrop filter
never looks at the subtree at all. Both can be set on one control at once; section 3 says what the layer
order is and why it is forced.

It is also not `Win32MenuWindow.BlurBackdrop`
(`src/backends/Kolvir.Backend.Win32/Win32MenuWindow.cs:738`), which captures the window, blurs the capture
and draws it back. That is a window-level effect done outside the control tree; it cannot be scoped to a
control and it pays a full-surface snapshot. Nothing in this note needs it.

"Clean" means one specific and checkable thing: **max per-pixel channel error <= 2/255 against a correct
blur of whatever is behind the card, including the outermost row and column.** The reference is built
independently - the same scene on a surface padded far enough that no convolution support reaches a
boundary, then compared at identical coordinates. Both plausible backdrops are covered: a pattern that
continues under and past the card, and a backdrop that ends exactly at the card's edge. Both are 0.

The second case is the limit of the claim and worth stating plainly: the correct blur of a hard backdrop
edge is itself a soft transition, so "clean" means "the card shows exactly what a correct blur of what is
behind it would show", not "the card shows a constant colour".

## 2. API

`Control.BackdropFilter`, of type `BackdropFilter?`, next to `Control.Filter` (`Core/Control.cs:2111`). It
is **not** a reuse of `ControlFilter`, and the reason is construction cost. `ControlFilter` is a realized
Skia object: its factories build the `SKImageFilter` eagerly (`ControlFilter.Blur`,
`Core/ControlFilter.cs:77`), which is why it is `IDisposable` and is meant to be created once and held. A
VDOM-style application rebuilds its whole description on every render, so reuse would mean one
`SKImageFilter` per control per render, allocated and disposed to say nothing. That is the cost 2.3 exists
to prevent, and it cannot be prevented by an `IDisposable` type whose construction is the allocation.

### 2.1 The description

`BackdropFilter` is a cheap immutable description with value equality - the same shape as `FontOverride`
(`Core/FontOverride.cs`), which records the same argument for the same reason, and the equality pattern of
`RowOrColumnStyle` (`Layout/RowOrColumnStyle.cs:93`).

```csharp
// Core/BackdropFilter.cs
public abstract class BackdropFilter : IEquatable<BackdropFilter>
{
    internal BackdropFilter()
    {
    }

    internal abstract BackdropFilterRealization Realize();

    public abstract bool Equals(BackdropFilter? other);

    public override bool Equals(object? obj) => Equals(obj as BackdropFilter);

    public override int GetHashCode() => HashCode.Combine(GetType());

    public static bool operator ==(BackdropFilter? left, BackdropFilter? right) =>
        left is null ? right is null : left.Equals(right);

    public static bool operator !=(BackdropFilter? left, BackdropFilter? right) => !(left == right);
}

// Core/BackdropBlur.cs - the only subclass, and the only file in the library that names it.
public sealed class BackdropBlur : BackdropFilter
{
    private readonly float _sigma;

    public BackdropBlur(float sigma)
    {
        if (float.IsNaN(sigma) || sigma < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(sigma), sigma, "A blur sigma cannot be negative.");
        }

        _sigma = sigma;
    }

    public float Sigma => _sigma;

    internal override BackdropFilterRealization Realize() => _sigma <= 0f
        ? BackdropFilterRealization.None
        : new RealizedBlur(SKImageFilter.CreateBlur(_sigma, _sigma), MathF.Ceiling(3f * _sigma));

    public override bool Equals(BackdropFilter? other) =>
        other is not null && other.GetType() == GetType() && ((BackdropBlur)other)._sigma == _sigma;

    public override int GetHashCode() => HashCode.Combine(GetType(), _sigma);
}
```

The constructor stores the radius and nothing else: no `SKImageFilter`, no cached realization, no lazy
state. Two `BackdropBlur(8f)` instances are equal, interchangeable, and free to rebuild. `GetType()` in the
comparison is what keeps a future `BackdropTint(8f)` from ever equalling one - the rule `RowOrColumnStyle`
uses so that a row style never equals a column style with the same numbers.

The sketch omits the XML documentation every public member needs (`CS1591` is an error for the projects
that ship, `Kolvir` among them - `Directory.Build.props:40`); section 6.1 drafts all three of them, and
the two things they must state plainly are the internal constructor's restriction and the direction of
`Reach`.

The constructor is plain `internal`, not `protected internal`. That is the whole mechanism: an outside
assembly cannot chain to an internal base constructor, so `BackdropFilter` can be extended only inside
core, while applications can still name the type, hold it, compare it and assign it. It is the same
restriction, for the same reason, that `FontOverride` takes (`Core/FontOverride.cs:36`).

**Two files, not one.** `Control` and `UiHost` name only `BackdropFilter` and
`BackdropFilterRealization`: no type test, no `switch` on subclasses, no factory. The subclass lives in
its own file so that its trimmability is a property of the file rather than of a comment - see 2.4.

`BackdropBlur(0)` is a no-op, by the same rule `ControlFilter.Blur(0)` already follows
(`Core/ControlFilter.cs:71`): it realizes nothing, so there is no layer and the reach is zero, and the
control repaints exactly as it would unfrosted. That is expressed inside `Realize()` on purpose, so that
`Control` never tests a radius and its only dependency stays the abstract type. A negative or NaN radius
throws in the constructor, matching `ControlFilter.ValidateSigma` (`Core/ControlFilter.cs:235`).

Composed filters are not part of this API yet. The spike measured a blur composed with a colour filter as
byte-identical to the blur alone, so the first subclass that composes them - a `Then`, a `Tint` - adds no
new rendering risk; it will be a second subclass of the same base. Only `BackdropBlur` exists for now.

### 2.2 Realization, ownership, and the use-after-dispose hazard

The requirement is that `BackdropFilter` expose whatever internal members `Control` needs to set up the
processing and to clean it up when the filter is replaced or nulled. That collides with 2.1 unless
ownership is pinned down, because a value-equality description is eminently shareable: an application will
hold one `static readonly BackdropBlur(8f)` and assign it to five controls. A cleanup call made *on the
instance* would then dispose something four other controls are still painting with - a use-after-dispose
that appears only once two controls share one filter, which is the common case and not the edge case.

The invariant that decides the shape:

> **A control never disposes, mutates or caches anything on a `BackdropFilter`. A `BackdropFilter` is
> immutable and shared. Every per-use Skia object is created for, owned by, and disposed by the control
> that created it.**

So `Realize()` does not mean "prepare this filter". It means "give *me* my own realization", exactly one
per assignment, and it returns an internal handle that owns the Skia side. That is the one internal call
`Control` makes per assignment, and the handle's `Dispose` is the counterpart call; the vocabulary is the
repository's own - `FontManager.Realize` turns a `Font` into a `RealizedFont` the same way
(`Core/FontManager.cs:89`), for the same shape of problem. The handle:

```csharp
// Core/BackdropFilter.cs
internal abstract class BackdropFilterRealization : IDisposable
{
    /// <summary>The filter to hand to the layer's Backdrop, or null when this is a no-op.</summary>
    public SKImageFilter? ImageFilter { get; protected init; }

    /// <summary>How far outside its bounds this control's pixels depend on the device.</summary>
    public float Reach { get; protected init; }

    public abstract void Dispose();
}
```

The reach is named for what it is - the inward sampling reach - and not `Margin`, which in this codebase
already means the opposite direction (how far a filter's *output* reaches past its input, `ControlFilter`).
Putting one word on both sides of one inequality is how a future reader inverts it, and an inverted reach
is a stale frame rather than a seam.

`Control` holds the handle and exposes it internally, which is also what section 4 reads:

```csharp
private BackdropFilter? _backdropFilter;
private BackdropFilterRealization? _backdrop;

internal BackdropFilterRealization? RealizedBackdrop => _backdrop;
```

`Control.Render` uses `_backdrop?.ImageFilter`, and `UiHost`'s global rule uses `RealizedBackdrop?.Reach`,
so no part of the rendering or invalidation path names a subclass either.

The handle's `Dispose` is the only place a realization is freed, and there are exactly three call sites:
the setter replacing a value, the setter nulling one, and `Control.Dispose(bool)` (`Core/Control.cs:3822`)
- the last of which is a case `ControlFilter` does not have, because a control never owns a
`ControlFilter`. `BackdropFilterRealization.None` is a stateless singleton whose `Dispose` does nothing,
so a `BackdropBlur(0)` realizes no Skia object at all and still obeys the invariant: what may not be
shared is state, not a stateless constant. `RealizedBlur` is the other handle - the one `BackdropBlur`
returns - named after `RealizedFont`, owning one `SKImageFilter` and the reach that goes with it.

**Per-control realization is the decision.** A control realizes its own filter and no intern table, no
registry and no shared-lifetime machinery is built. The reason is the expected population: the number of
backdrop filters live in a UI at any one time is small. Combined with 2.3, that also bounds how often
realization happens at all - once per actual radius change per control, not once per render - so the
alternative `Font` / `RealizedFont` / `FontManager` shape, which exists for a description used by hundreds
of consumers, buys nothing here and would add a shared lifetime for the filter to answer. Section 4.2
states the premise this rests on and the one scenario that would break it, and section 6 is how that
premise reaches applications.

The decision is cheap to revisit because of the seam: interning would be one method body inside
`Realize()`, invisible to `Control`, to `UiHost` and to every subclass. It is **not planned** and nothing
in this note proposes it: the answer to many frosted controls is application guidance rather than an
intern table (section 6), so nothing here needs revisiting unless the premise fails.

### 2.3 The property setter

The setter is where value equality earns its place. Assigning an equal filter must cost nothing at all -
no invalidation, no re-realization, no frame:

```csharp
public BackdropFilter? BackdropFilter
{
    get => _backdropFilter;
    set
    {
        if (Equals(value, _backdropFilter))    // the static object.Equals: null-safe, then virtual
        {
            return;
        }

        var realized = value?.Realize();
        var previous = _backdrop;
        _backdropFilter = value;
        _backdrop = realized;
        previous?.Dispose();
        InvalidatePaint(ClientRect, invalidateChildren: true);   // not Invalidate(): a frost cannot change any size
    }
}
```

Realize before disposing, so that a throw from `Realize()` leaves the control exactly as it was instead of
holding a description whose realization belongs to the previous one. A VDOM render that rebuilds
`new BackdropBlur(8f)` on every pass reaches the `return` and does no work - which is the point, and is the
argument `FontOverride` records for `InheritedFont.WithSize(14f)`.

**Why not plain `Invalidate()`.** `Invalidate()` is `Invalidate(ClientRect, true)` (`Control.cs:3005`) and
both region overloads open with `InvalidateMeasure()` (`:3026`, `:3052`), which clears the measure epoch
and has the control re-measured by the next layout pass. A backdrop filter takes no part in measurement -
it does not change the size the control wants and it is not measured - so a radius change **cannot** alter
any size, and a slider being dragged would clear the measure epoch at pointer-move rate and re-measure the
control, and any auto-sized ancestor, for a change that is purely paint.

The fix is small and local: factor the body of `Invalidate(SKRegion, bool)` below its `InvalidateMeasure()`
into a private `InvalidatePaint(SKRegion, bool)`, and have the public overloads keep calling
`InvalidateMeasure()` first exactly as they do now. The setter is then the one caller of the paint-only
path, and the comment at `:3024` stays true for every public caller. For the public API this is a pure
refactor: nothing about a public call changes, and the new caller's effects are identical apart from a
measure that provably cannot find anything. `Filter`'s setter has the same pointless measure today
(`:2122`); this note does not change it, it only stops the new API from copying it.

### 2.4 Trimming

`Kolvir` is `IsAotCompatible` (`src/core/Kolvir/Kolvir.csproj:10`). Nothing here needs
`DynamicallyAccessedMembers` or `DynamicDependency`, because the dependency graph is ordinary virtual
dispatch from `Control` to `BackdropFilter.Realize()`, and the library's only reference to `BackdropBlur`
is in the file that defines it. An application that sets the property roots the subclass by naming it,
which is the intent; one that does not gets the subclass and its Skia calls trimmed away and keeps the
abstract type, which is a few bytes of vtable.

The VDOM attribute mapping is deferred (section 8), but the property is a plain settable property on
`Control` with value equality, which is exactly the shape the attribute writer needs: it assigns a
description per render and relies on the setter deciding that nothing changed.

## 3. Render seam

There is one seam. `Control.Render(SKCanvas)` (`Core/Control.cs:2888`) already clips to the control's
client rect (`:2917`), then builds the shared layer for `Opacity` and `Filter` (`:2924`), then paints
background, selection, content, children and border, then restores. The frost layer goes **between the
clip and the shared layer**:

```csharp
        // A backdrop filter samples the surface this control is drawn onto, so it goes on before
        // anything the control paints. It is confined by the clip above, not by Bounds: Bounds is
        // an allocation hint and setting it alone blurs the whole canvas. The realization belongs
        // to this control, not to the shared BackdropFilter that produced it (section 2.2).
        var frost = _backdrop?.ImageFilter;

        if (frost is not null)
        {
            canvas.SaveLayer(new SKCanvasSaveLayerRec { Bounds = local, Backdrop = frost });
        }

        // ...the existing layer, background, selection, content, children, border...

        if (frost is not null)
        {
            canvas.Restore();
        }
```

About a dozen lines including the comment. Note the two things the spike settled: `Bounds` is only an
allocation hint, and the filter's *input* is the whole device while its *output* is confined by the clip
- `clip = card` renders byte-identically to `clip = whole surface`. So the existing clip above it is the
entire scoping, and it is already correct.

**Why the frost layer is outside the shared layer and is not merged into it.** The backdrop filter samples
the surface the control is being painted onto, and that surface is the real device only if nothing has put
a layer above the frost. `Opacity` and `Filter` need a layer *around the subtree*, so the order is forced:
frost outermost, subtree layer inside it. The two cannot share a layer at all, which is why the `layer`
paint at `:2924` is left exactly as it is and the frost gets its own. The ordering has a consequence an
application will notice immediately, and 3.2 is it.

### 3.1 The frost cannot be inside any other layer - the backdrop root

If a frosted control is painted inside an ancestor's layer - any ancestor with `Opacity < 1` or a non-null
`Filter`, since both create the same layer at `:2934` - it renders **as if it had no backdrop filter at
all**: max error 82/255, which is precisely the profile of a plain translucent card. Inside a layer, "the
surface" is the ancestor's offscreen, and the ancestor's offscreen contains the subtree rather than the
backdrop, so the card samples nothing and paints what is under it in the layer, which is nothing.

This is not a Skia bug and not something to work around. CSS has the same rule and states it explicitly
under the name **backdrop root**: an element with `opacity < 1`, a filter, a mask or a transform creates
a backdrop root, and a `backdrop-filter` inside it filters that root rather than the page. We differ only
in that where CSS renders the ancestor's root as everything painted into it, we render it as empty - which
is strictly worse, and is why this has to be loud.

**Proposed: a check that throws in `DEBUG`.** At the frost layer in `Render`, in debug builds only, walk
`Parent` upward looking for `OpacityAlpha(opacity) < 255` or a non-null `Filter`, and on a hit throw
`InvalidOperationException` naming the frosted control and the ancestor responsible. Every other failure
in this design is a band or a seam that a test can catch; this one is a card that merely looks unfrosted,
which reads as a style choice rather than a bug. The walk is depth-bounded, runs only for controls that
have a frost, and is debug-only. It cannot be a validation in the `Opacity` or `Filter` setter, because
those are set before the frosted child exists or is reparented in; only the paint pass sees the whole
chain at once. In release builds it paints what it can and says nothing - a library that throws mid-frame
is worse than one that looks unfrosted.

This is a correctness defect and not a performance trade, so section 6's guidance does not cover it and
nothing there licenses rendering it wrong: an application may choose to have fewer frosted controls, but
it cannot choose to have this one render as if unfiltered, and the check stays a throw.

### 3.2 The frost does not fade

The ordering above has a consequence that follows from it rather than from a measurement, and it is the
opposite of what an application will expect. `Opacity` on a frosted control fades **only that control's own
painted content**: the shared layer composites the subtree at 50% *into* the frost layer, and the frost
layer then composites at full alpha. So the blurred backdrop is drawn at full strength from the first
frame, and the text fades in over glass that was already there.

`Toast` is exactly this case. `Controls/Toast.cs:239` assigns `Opacity` on itself to run its fade, and its
own remarks at `:197` describe the whole message compositing as one - so a frosted toast pops its glass
instantly and then fades the message over it. That is the canonical frosted-and-animating widget and the
first thing anyone will try.

It is **not** fixable with this construction. Fading the frost together with the content requires the two
to composite as one group at reduced alpha, which puts the frost inside a layer - which is the 3.1 failure.
The two properties cannot both hold at once.

Capture **does** fix it, because the blurred backdrop becomes an image the control draws through its own
opacity paint, so one paint at reduced alpha fades the glass and the content together. That is a genuine
argument for the capture path, and a different case from 3.1, which capture does not fix.

**Disposition: documented, not fixed in v1.** Section 6 tells applications that a frosted control's own
`Opacity` does not fade the frost, and fading a frost belongs to the capture path (section 8).

## 4. Invalidation

A frosted control's pixels are a **function of the device**, not a cache of its own state. Two
consequences, and both of them break an assumption the repaint code is built on:

- Damage under the control changes its pixels out to a reach of `ceil(3 sigma)` **inward**, and a partial
  repaint cannot express that, because the blur inside the repainted area samples pixels just outside it
  that still hold the old backdrop. Sampling needs more room than painting.
- Damage **outside** the control, within that reach, changes its pixels as well, even though nothing in
  the control's state changed and no damage region contains any part of the control.

The spike measures both: painting only the damage, which is what `UiHost` does today, leaves 33/255 at
sigma 7 - a seam around the damage outline *inside* the card plus a ring beyond it - and damage entirely
outside the card 6 px away leaves 9/255 with nothing invalidating the card at all. Repainting the whole
card is 0 in both cases.

One mechanism explains the ring, the chained cases and the local rule: **a frosted control's own output
is inside its bounds, and its sampling footprint is its bounds expanded by the reach, so a frosted control
samples its own previous frame - and any neighbouring frosted control's previous frame - wherever they
overlap or adjoin.**

### 4.1 Local: a frosted control cannot be repainted in pieces

`Control.Invalidate(SKRegion, bool)` (`Core/Control.cs:3050`) already has the clause for this, for an
unrelated but identical reason, at `:3072`:

```csharp
        if (_filter is { HasMargin: true })
        {
            area.Op(ToRectI(ClientRect), SKRegionOperation.Replace);
            invalidateChildren = true;
        }
```

**A frosted control needs the same clause.** `HasMargin` says "my layer cannot be built from a partial
paint"; a backdrop filter says the same thing for a different reason, and the remedy is identical - paint
the whole card. So: if `_backdrop is { Reach: > 0f }`, replace the area with `ClientRect` and set
`invalidateChildren = true`. The reach is the realization's, so a future subclass whose processing has no
inward dependence - a tint - keeps fine-grained invalidation without a clause of its own.

This covers damage that arrives at the control itself - its own content and its own children. It does not
cover damage elsewhere in the window, and cannot: `Control.Invalidate` clips the area to `ClientRect` and
hands it to `Parent.ChildInvalidate` (`:3102`-`:3111`), so an area that does not touch this control never
passes through this control. That half is 4.2.

### 4.2 Global: the rule, and its closure

In `UiHost`, at frame start. `Control.Invalidate` cannot do this and no other control can see it, so the
rule lives in `PaintCore`, immediately after `FlushArrangements()` and the theme-font layout block and
before `_dirty` becomes `area` (`UiHost.cs:891`-`:905`). Frame start rather than invalidation time, for
two reasons: layout may have moved the controls since the last frame, and the dirty region is complete
there and may still be growing anywhere else. The pass being amended - what `_dirty` holds and what it
costs - is `dev-docs/PARTIAL-DAMAGE-AND-FILL-COST.md`.

The rule, as one condition, over every visible control `B` whose realization has a non-null `ImageFilter`
and a reach `R` greater than zero:

```
if D intersects (B (+) R)  then  D := D union B
```

with `R = ceil(3 * sigma)` and `D` the dirty region. Then close it: a repainted frosted control is damage
for every other frosted control within `2R`, in either z-order, so the test runs again over the grown
region until a full pass adds nothing.

Measured, sigma 7: `D` alone leaves 26 in A and 0 in B; `D union A` leaves 26 in A **as well as** in B,
because A's filter samples B's last-frame output inside A's reach; `D union A union B` is 0. With three
chained 200x180 cards 10 px apart, `D union A union B` still leaves 3 in C and only
`D union A union B union C` is 0. So one extra pass is not enough in general.

The loop is a **monotone closure over a finite set of controls**: each pass either adds at least one
whole control's bounds to the region or changes nothing, so it terminates in at most `|C|` passes and
cannot oscillate. In practice it settles in one pass for any two frosted controls more than `2R` apart,
because only controls within reach of one another can chain at all.

**The whole rule rests on the frosted population being small, and that is an assumption rather than an
accident.** It is what makes 4.5's shape sufficient: a one-flag gate, one collected list, and `n` region
intersections per pass. With a handful of frosted controls that is a handful of intersections per frame,
so no spatial index, no per-frame walk of the registry and no bucketing are needed - and that, together
with 2.2's per-control realization, is the whole scaling story. The assumption is not engineered around;
it is published to applications as guidance (section 6).

The case that would break it is a virtualised list whose rows each carry frosted chrome, which is the one
realistic way to get many frosted controls on screen at once. What breaks there is not the filter count but
this closure: each pass scans every frosted control and the region may need up to `n` passes, so the loop
is **O(n squared)** region intersections - 100 at ten controls, 10,000 at a hundred, trivial in absolute
terms but quadratic. If it ever became a real problem, one way to revisit it would be to bucket or spatially
index the frosted controls by reach so only mutually reachable pairs are tested; that is **not planned**,
because the decision is that an unusual screen's cost is the application's to manage. Note also that the
loop would not be the dominant cost even then: the damage floor is, since every frosted control repaints
whole for any damage within its reach, so `n` frosted rows means `n` whole repaints per frame before this
closure is consulted - and no amount of indexing changes that.

The three candidate rules, and why only one of them is exact:

| repaint region | max error (sigma 7) | verdict |
|---|---|---|
| `D` (today) | 33 | seam inside the card and a ring beyond it |
| `D (+) R` | 23 | interior perfect, outer edge wrong - pixels there sample stale card content |
| `D (+) 2R` | 26 | strictly worse: paints a wrong band one reach further out |
| `D union B` | **0** | exact |
| whole surface | 0 | exact but unnecessary; the stale pixels are confined to the card |

### 4.3 The trigger radius is deliberately wider than the visible reach

Measured reach - the distance beyond which outside damage stops changing the card's pixels in 8-bit output
- is 9/16/41 px at sigma 4/7/16, and `ceil(3 sigma)` is 12/21/48, wider by 3, 5 and 7 px. The trigger uses
`ceil(3 sigma)`.

The discriminating measurement is a block 30 px from the card: its effect on the card is 0 at sigma 7
(reach 21) and 1/255 at sigma 16 (reach 48). The same 30 px is outside one reach and inside the other, so
the trigger has to scale with the filter and cannot be a constant.

Why not exactly the visible reach: 41 px is where the tail stops rounding up to a visible 1/255, not where
the dependence stops. Below that the card still depends on the backdrop, by less than half a code value,
and anything that changes the card's tint, the output precision, or how the filter is composed can lift it
back above one. The 7 px of margin is free - the test is one intersection - and it is the direction that
fails safe: too wide costs one unnecessary repaint, too narrow is a stale frame.

### 4.4 Unbounded reach

No subclass that ships has an unbounded reach - `BackdropBlur` never does, because `ceil(3 sigma)` is
finite - but the rule has to handle one, because the reach is a `float` the base can report and a future
subclass may report `float.PositiveInfinity`. The spike measured the rule against an equivalently
unbounded filter: the trigger then always fires, so any damage anywhere repaints the card. At a gap of
300 px, repainting `D union B` was still exactly 0 - it is what a correct frame needs, because a control's
whole bounds is always a superset of the pixels that changed. An unbounded reach is therefore
**expensive, not wrong**, and it does not require `_dirtyAll`: the rest of the surface is untouched.

The only hazard is arithmetic. `SKRectI.Inflate(float.PositiveInfinity)` overflows to garbage, so a
non-finite reach must short-circuit to "always true" before any rect is inflated rather than being fed to
`Inflate`.

### 4.5 Practical notes

- **Gate the walk with one monotone flag, not a counter.** The host keeps a flag that says "this host has
  seen a backdrop filter", set when one is assigned to a control belonging to it and when a control
  carrying one arrives through `AttachHost`, and never cleared - so it can only over-report. The whole pass
  short-circuits on it before collecting, which is one integer compare on the hottest path there is.
  `BackdropBlur(0)` realizes nothing and never sets it. A counter of frosted controls would be tighter, but
  it has to be exactly right at four write sites - assignment, removal, `Visible`, teardown - and being
  wrong about one of them means missing a frosted control for the life of the host, which is a stale frame
  rather than a wasted walk. The flag is what makes the no-frost case free in the literal sense: an
  application that never uses a backdrop filter costs one compare per frame and never walks a tree, even on
  the first partial frame after a reparent or a visibility change. A counter alone does not deliver that,
  because the collected list still has to be rebuilt once to learn it is empty.
- **Cache the list of frosted controls, not their rectangles.** Walk the tree once and keep the list,
  rebuilding it only on structural change (add, remove), visibility change, attachment, and `BackdropFilter`
  assignment. It holds controls; each control's surface rectangle is resolved when the rule runs. A
  rectangle cannot be cached, because `Bounds` is in the parent's content space and a scrolling container
  moves its children by changing `GetChildOffset` with no callback at all - a stored rect goes stale the
  moment the container scrolls and there is no bounds-change hook to notice, which is why the earlier draft
  of this note asking for invalidation "when a control's bounds change" could not have been implemented.
  Resolving per expansion is not a regression: it is one ancestor walk per frosted control per frame, the
  same order as the collect walk it replaces and strictly less than the whole-tree walk the cache exists to
  avoid - and because it is, the small-population premise of 4.2 is sufficient rather than merely usual.
- **Collect from all three render roots.** `_menuBar`, `_root` and every overlay (`UiHost.cs:965`-`:968`)
  all paint into the same surface, so a frosted control in any of them is affected by damage anywhere and
  can affect any other. A pass that only walks `_root` is wrong.
- **Bounds must be in surface space.** `Control.Bounds` is in the parent's client-rect coordinates, so the
  surface rect is a fold up the chain. `Control.TranslateToParent(SKRegion)` (`:3139`) already does the
  region form; the rule wants a rect form of the same fold.
- **Over-damage inside a clipping ancestor is safe.** The rule can add a frosted control's bounds that a
  scrolling parent has clipped away; `ClipToPaintArea` clips it back out, and `Panel` already narrows the
  area on the way up, so nothing extra is painted and nothing extra is lost.
- **`Opaque` needs no change.** `Control.Opaque` (`:2126`) already reports a filtered control as not opaque
  because a filter can leave a pixel translucent, and it is an observation about *coverage* - whether
  anything behind the control can show through. A backdrop filter changes what the control paints, not
  whether it covers, so a frosted control with an opaque fill is still opaque and the parent may still skip
  the background under it.

## 5. Cost

Raster only - `SKSurface` on `Rgba8888/Premul`, Win32 natives, no GPU backend. One 400x300 card on a
1920x1080 surface, median of 40 frames. These are the measurements behind section 6's guidance, not the
guidance itself:

| sigma | no filter | `SaveLayer(Backdrop)` | capture-and-blur |
|---|---|---|---|
| 4 | 0.52 ms | 1.26 ms | 3.53 ms |
| 8 | 0.52 ms | 1.34 ms | 3.78 ms |
| 16 | 0.51 ms | 1.41 ms | 3.91 ms |
| 64 | 0.51 ms | 1.98 ms | 8.07 ms |

- **Marginal cost is ~0.8 ms per 400x300 card and it is flat in sigma** up to 16, because Skia's blur is a
  three-pass box approximation with a per-pixel constant. A large, soft blur is nearly free; only the
  region it covers grows. At sigma 64 the cost rises because the filter's input region is 2.7x the area at
  sigma 16.
- **Marginal cost is nearly flat in surface size** (0.79 ms at 1280x720, 0.80 ms at 1920x1080, 1.12 ms at
  3840x2160 at sigma 8), so it is the card's size that matters, not the window's.
- **Allocation**, geometric from the construction and not measured at the Skia level: the `saveLayer`'s
  clip area is 468 KiB - the 400x300 card's own area, not the surface's, which is what section 6's layer
  guidance rests on; the blur's intermediate is the filter region, 548/621/781 KiB at sigma 4/8/16.
  Capture-and-blur would add an 8.3 MiB full-surface snapshot copy on top.
- **Realization is per control, not per frame.** The `SKImageFilter` is created when the property is
  assigned and lives until it is replaced or the control is disposed (2.2), so none of the figures above
  change with how many controls share a sigma value. What multiplies is the filter objects themselves -
  `N` controls using one sigma hold `N` equal filters - and possibly Skia's own per-filter caches. Whether
  those caches are shared between two equal but separate filters was not measured; the decision in 2.2 does
  not depend on the answer, because the number of frosted controls is expected to be small enough that the
  objects themselves are not the budget.
- **The damage rule in the common case** - a static frosted card with a 60x60 block animating under it:
  full repaint 11.3 ms, `damage union card` 2.49 ms, damage only 0.67 ms. The rule repaints 6.4% of the
  surface for 0.21% damage, so it keeps a 4.5x saving over a full frame; the extra 6.2% is exactly what
  correctness costs.

## 6. Guidance for application developers

The cost of this feature is structural rather than subtle, and the decision is that applications manage it
rather than the library engineering around it: one frosted toolbar is the intended use and is cheap, and a
screen full of frosted controls is the application's problem. Nothing below is a mitigation the library
performs; it is what an application has to know, and 6.1 is the same content as the XML documentation,
because the design note is for us and IntelliSense is what an application developer actually reads.

**Assign a backdrop filter only where the design genuinely needs one, and keep the number of controls
carrying one small.** That is the whole of the guidance. There is no tuning knob - a control either has a
frost or it does not - so the only lever an application has is the count.

**A frosted control repaints its whole bounds for any damage within reach of it.** This is the part nobody
would guess. If anything is repainted within `ceil(3 sigma)` of a frosted control - including damage
entirely outside its own bounds, and including damage nowhere near it when the blur is large - the control
repaints all of itself, because no partial repaint of a frosted control can be exact (4.1, 4.2). That is
required for correctness and is not a tunable. Two consequences an application will feel: a screen full of
frosted controls effectively disables partial repaint, and a frosted control over animating content costs
its own area on every frame no matter how small the damaged rectangle is.

**The layer is the control's own area, and the blur's input is that area grown by the reach.** Skia
allocates the frosted layer for the clip in force, which for a control is its own bounds: the frost layer
is created *after* `Control.Render` clips to `ClientRect`, so it can never be larger than the control
itself. The measured figure for a 400x300 card is 468 KiB - the card's area, not the 1920x1080 surface's.
Two things follow for an application. A frost on a large control costs the large control even if only a
small part of it reads as glass, so put the frost on the smallest control that can carry the look. And a
clipping ancestor - a scrolled viewport - narrows the layer for free, because it narrows the control's paint
as well. Splitting one frosted area into several controls gains nothing on layer area, since the tiles sum
to the same; it only adds a frost halo and a damage floor per tile.

One correction to the shorthand this section first carried, because it is easy to believe: a small frosted
card inside a container that clips to a much larger rect does **not** pay for the container's clip. The
control's own clip is already in force when the frost layer is created, so the container's clip can only
make it smaller.

**Do not tune the blur radius for performance.** Marginal cost is flat in sigma because the blur is a
three-pass box approximation: a soft 16 px blur costs about what a tight 4 px blur costs over the same
area. Choose the radius for the look. The measured milliseconds are in section 5 and are not repeated in
application-facing documentation, because the numbers age and the structure does not.

**`Opacity` does not fade the frost.** A frosted control that fades itself - a toast, or anything else
that animates its own opacity - draws its glass at full strength from the first frame and fades only its
own content over it (3.2). If the glass has to fade with the content, that cannot be done with a backdrop
filter in this version: do not animate `Opacity` on a frosted control, and design the animation so the
control does not have to fade.

**Rebuilding the description every render is free.** Assigning a filter equal to the current one neither
invalidates nor realizes anything (2.3), so a VDOM-style application that constructs a fresh
`BackdropBlur` per pass should not be told to cache it.

### 6.1 The XML documentation

`docs.yml` builds the published guide by generating the control reference from the library's XML
documentation, and `CS1591` is an error for the projects that ship (`Directory.Build.props:40`), so a
missing or thin doc comment on a public member is a build break rather than a nicety. The three public
members are `Control.BackdropFilter`, the abstract `BackdropFilter` and `BackdropBlur`; each needs a
summary and remarks, and the remarks are where the guidance above goes - in structural terms, with no
timings.

```csharp
    /// <summary>Blurs what is behind the control, clipped to the control's own bounds.</summary>
    /// <remarks>
    /// <para>
    /// The control's own content - its text, its children, its border - is painted over the frost and is
    /// not blurred. A backdrop filter and <see cref="Filter"/> are different things that can be set on
    /// one control at the same time: this property blurs the surface the control is painted onto, while
    /// <see cref="Filter"/> filters the control and its subtree.
    /// </para>
    /// <para>
    /// <b>Use sparingly.</b> Assign one only where the design genuinely needs it, and keep the number of
    /// controls carrying one small on any one screen. A single frosted control is inexpensive; the cost
    /// is structural and compounds badly. A frosted control repaints its whole bounds whenever anything
    /// is repainted within reach of it - including damage outside its own bounds - so a screen full of
    /// them effectively disables partial repaint, and one over animating content costs its own area on
    /// every frame however small the damaged rectangle is. The layer is allocated for the control's own
    /// area rather than the part of it that is visible, so put the frost on the smallest control that can
    /// carry the look. The blur radius is not a cost lever: the cost is flat in radius.
    /// </para>
    /// <para>
    /// Assigning a filter equal to the current one does nothing - no repaint and no allocation - so a
    /// render pass that rebuilds the description every time costs nothing.
    /// </para>
    /// <para>
    /// <see cref="Opacity"/> on this control fades its own content and not the frost: the glass is drawn
    /// at full strength from the first frame. A control that fades itself in - a toast - shows the frost
    /// immediately and fades its message over it, so do not animate the opacity of a frosted control.
    /// </para>
    /// <para>
    /// The control must not be painted inside a layer, which means no ancestor may have an
    /// <see cref="Opacity"/> below one or a <see cref="Filter"/>. Inside a layer the filter samples that
    /// layer instead of the surface behind the control and renders as if it were not set. This is the
    /// rule CSS calls a backdrop root, and a debug build throws rather than drawing it wrong.
    /// </para>
    /// </remarks>
    public BackdropFilter? BackdropFilter { get; set; }

    /// <summary>Describes the filter that blurs what is behind a control.</summary>
    /// <remarks>
    /// <para>
    /// A description, not a rendering object: it is immutable, cheap to construct and compares by value,
    /// so a render pass can build a fresh instance every time and assign it - <see
    /// cref="Control.BackdropFilter"/> ignores an assignment that equals the current one. The filter Skia
    /// draws with is created per control that uses the description and is owned by that control, so one
    /// instance may be shared by any number of controls and is never disposed by them.
    /// </para>
    /// <para>
    /// This type can only be extended inside the library, so the set of backdrop filters available is
    /// Kolvir's. See <see cref="Control.BackdropFilter"/> for the cost guidance that applies to all of
    /// them.
    /// </para>
    /// </remarks>
    public abstract class BackdropFilter : IEquatable<BackdropFilter>

    /// <summary>A Gaussian blur of what is behind the control.</summary>
    /// <remarks>
    /// <para>
    /// The cost does not depend on the radius: a large, soft blur costs about what a tight one costs over
    /// the same area, because the blur is a box approximation, so choose the radius for the look.
    /// </para>
    /// <para>
    /// How far the blur samples past the control's edge grows with the radius as <c>ceil(3 sigma)</c>,
    /// and so does the distance at which damage outside the control repaints it whole. See
    /// <see cref="Control.BackdropFilter"/> for the rest of the cost guidance.
    /// </para>
    /// </remarks>
    public sealed class BackdropBlur : BackdropFilter

    /// <summary>Creates a blur with the given radius.</summary>
    /// <param name="sigma">
    /// The standard deviation of the blur, in logical pixels. Zero disables the effect rather than
    /// drawing an unfiltered layer.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="sigma"/> is negative or not a number.
    /// </exception>
    public BackdropBlur(float sigma)
```

## 7. Demo page

The only manual verification this feature will have, and the harness for the invalidation rule - 7.2 is
exact about which parts of it the page covers and which it does not. The specification is the user's; the
decisions marked **(call)** are mine and can be revisited.

**What the page shows.** A grid of individually coloured 20x20 cells filling the available area, each cell
recolouring itself to a random colour when clicked. Above it in z-order, a movable panel carrying the
backdrop filter, with a label inside it. A slider sets the blur radius and a button turns on a 500 ms
auto-recolour of the grid.

Both are children of the stage panel, the grid added first and the frosted panel second: children paint in
order, so later is on top, and the panel's `Bounds` is then in the stage's client coordinates, which is the
space the clamp works in.

| piece | what it is for |
|---|---|
| the cell grid | damage at a cell's granularity, so a click damages one 20x20 rect |
| the frosted panel | the feature - the only thing on the page that uses it |
| the label inside the panel | the assertion: the panel's own content is not blurred |
| the readout label inside the panel | damage **inside** the frost: its text follows the slider, and it is the only thing on the page that makes 4.1 load-bearing |
| dragging the panel | damage from `Bounds` changing, old rect and new |
| the radius slider | that replacing the description is cheap, and that the reach follows the radius |
| the 500 ms button | the stress case, and the damage floor section 6 warns about |

### 7.1 The cell grid is one control, not a table of children **(call)**

The user's words are "a table of individually colored 20px square cells". The look and the behaviour are
the same either way, but a page's worth of 20 px cells in a 1280x820 stage is well over two thousand
children, which turns the 500 ms toggle into a layout benchmark and gives a misleading cost signal for the
one thing the page exists to demonstrate. So it is **one** custom-painted control, subclassing `Control`
and overriding `OnPaint(SKCanvas, SKRect)`, which paints the cells and hit-tests clicks against them
itself. It still calls `Invalidate` for the one changed cell, with
`invalidateChildren: false`, so the damage path the rule works on is genuinely exercised rather than
bypassed.

If the real `TableLayoutPanel` was wanted as a demonstration of the table itself, this is the decision to
revisit - the cost of revisiting is one class.

### 7.2 What each interaction actually exercises

One correction to the framing this section first carried, because it decides what the demo is good for:

| interaction | damage | what it proves |
|---|---|---|
| click a cell under the panel | one small rect, inside the panel's bounds | the panel must repaint **whole**; without the global rule it repaints in pieces and the frost samples stale pixels just outside the damaged cell (the 26-33/255 seam) |
| click a cell beside the panel, within `ceil(3 sigma)` | one small rect, **outside** the panel | the trigger radius: without the rule the panel is never invalidated and keeps its old pixels (9/255 at 6 px, measured) |
| drag the panel | its old rect (`InvalidateAreaInParent`, `Control.cs:3188`) and its new rect (`OnBoundsChanged` -> `Invalidate()`) | moving needs nothing special; the spike measured a moved card as exact |
| change the radius | the panel's whole bounds | a real change realizes and disposes a handle, and the trigger uses the **new** reach |
| 500 ms auto-recolour | the whole grid, which contains the panel and its whole halo | **not** a correctness probe: everything the panel samples is inside the damage, so it would be right even without the rule. It is the cost probe - the whole grid plus the panel repainting whole every tick, which is exactly the damage floor |

So the toggle demonstrates the cost and the two single-click cases demonstrate the rule. That is worth
saying in the note because the toggle is the more impressive-looking one and it is the one that would
still pass with the rule removed.

**What the page as specified does not cover: 4.1.** Every interaction above either damages the panel's
whole bounds (drag, radius change) or originates outside the panel (both clicks), so the local clause never
has a smaller area to widen and fires inertly. The clause is load-bearing only when something *inside* a
frosted control changes: a child's `ChildInvalidate` reaches the panel's `Invalidate` with the child's
rect, and without the clause the panel would repaint in pieces around it, blurring its own stale output.

The readout label covers it **(call, approved in review)**: its text follows the slider - "blur sigma 8,
reaching 24 px" - so it changes only its own bounds and nothing else, which is the one construction on the
page that produces damage inside the frost with the backdrop untouched. It is sized to span most of the
panel's width over two lines, so that the area which would be repainted in pieces is a meaningful fraction
of the panel rather than a sliver, and so the seam it would leave is visible at a glance. Without it the
demo has no manual check on 4.1 at all, and the first symptom of a mistake there would be a user reporting
a band around the text of a frosted toolbar.

The label is the assertion and not filler: it distinguishes a working backdrop filter from one that has
accidentally become a `ControlFilter` on the panel, because a `ControlFilter` would blur the label as
well. The visual test looks at the label's edge, and at nothing else.

### 7.3 The controls **(call)**

**Dragging.** `CaptureMouse()` on mouse down and `ReleaseMouseCapture()` on mouse up (`Control.cs:2961`,
`:2967`), so a fast drag or one that leaves the panel keeps tracking. The panel's position is clamped to
its container's client rect, and moved by setting `Bounds` with the grab offset preserved so it does not
jump to the cursor.

**The radius slider.** A `TrackBar` from 0 to 16 with a default of 6, following `FiltersPage`
(`Pages/FiltersPage.cs:65`), whose handler assigns `_panel.BackdropFilter = new BackdropBlur(value)`. That
is worth doing per change precisely because it is cheap: the setter's equality check makes an unchanged
value a no-op (2.3), and a real change disposes the previous handle (2.2). Note the contrast with that
page's `ControlFilter` bookkeeping - the `_owned` list and the dispose dance disappear here, because a
control owns its realization and a `ControlFilter` is the page's to own.

Two ordering details the implementation has to get right: the invalidation that follows a radius change
uses the **new** reach, because that is what the assigned filter samples with; and removing a filter
(radius 0, which realizes nothing) needs no old reach, because removing it cannot change a neighbour's
content - the panel's own bounds are damaged either way, and the closure re-tests every neighbour against
*its own* reach.

**The 500 ms toggle.** `CreateTimer` is a member of `Control` (`Control.cs:2995`) and a `DemoPage` is not a
control, so the timer belongs to the cell grid: the grid creates it **stopped**, keeps it in a field, and
`CreateTimer` hands it back to the grid's owning list (`Own`), so it is disposed with the grid. The button
only starts and stops it. Every tick recolours the cells and invalidates the grid.

### 7.4 The page must be deterministic **(call)**

The screenshot set is rendered through the headless renderer from `docs/assets/screenshots/manifest.yml`
and compared by PNG bytes across builds; a page that differs from itself in two renders of the same build
is not a baseline at all, which is why `animated-gif` and `animated-webp` are excluded by name
(`dev-docs/BORDERS.md:412`). So:

- cell colours come from a seeded `Random` at construction, so the page before any click is fixed;
- the timer starts stopped, so the page does not animate unprompted;
- the panel's initial position and the label's text are fixed constants.

Note that the page is constructed once at start-up and kept for the life of the window
(`DemoUi.cs:605`), along with every other page, so the timer must not start merely because the page
exists. If any of the three points cannot hold, the page has to be excluded from the comparison by name
rather than left to diff every build.

The three points are necessary and not sufficient: they fix the page's inputs and say nothing about
anything else that varies between two renders - a caret, a blink, a scroll position. So the page is
**verified deterministic rather than assumed to be**: two renders of the same build must produce identical
PNG bytes, and the committed `docs/assets/screenshots/backdrop-filter.png` must hash the same as both. That
byte comparison is the property the manifest depends on, and it is the check to repeat whenever the page
changes.

### 7.5 Registration

A `BackdropFilterPage : DemoPage` in `src/demo/Kolvir.Demo.App/Pages/`, built like `BaselineAlignPage`
(`Pages/BaselineAlignPage.cs:23`), plus a tuple appended to the `Demos` table in `DemoUi.cs`. Append at the
end rather than in the middle: the comment above the tail of the table (`DemoUi.cs:589`) says new pages go
after `graphics-acceleration` so that adding one renumbers nothing above it, because a screenshot script
can name a page by `--page <position>`. Then an entry in `docs/assets/screenshots/manifest.yml` at
1280x820, which is what puts the page in the picture set the comparison renders; the `check` step fails on
a manifest entry whose page id is not in the sample's page table, so the two halves stay together.

The page is also a check on 3.1: if it is built with the panel inside a container that has an `Opacity`
below one or a `Filter`, a debug build throws at the first paint instead of quietly rendering an unfrosted
panel.

## 8. Deferred, with reasons

- **Every GPU backend.** All of the above is raster. Whether a Vulkan/D3D12/GL/Metal backdrop filter can
  read back the target it is drawing into, whether that forces a flush or a tile resolve, and whether the
  "input is the whole device" behaviour survives is unmeasured. If it does not hold, the construction
  needs the capture form, which is pixel-identical on raster at 4-5x the cost - and the damage rule is
  unchanged either way, because it is about which pixels are stale, not about how they are produced.
- **Fractional positions, rotation and rounded clips.** Every test was an integer-aligned axis-aligned
  rect. Nothing in the mechanism should change, but a card at `x = 100.5` with an antialiased rounded clip
  was not measured, and the quiet risk is that the outer half-covered column samples differently.
- **Clipping ancestors** (scrolling panels, popups). Argued safe and untested: an ancestor clip removes the
  card's pixels from the device entirely, so it cannot reintroduce stale input. The *layer* case is
  measured and is a real failure; the clip case is not the same thing.
- **The capture path, and the two cases that would justify it.** Capture-and-blur is byte-identical to the
  `SaveLayer` form on raster and costs 4-5x, so nothing in this note needs it on correctness. It is needed
  for one thing only: fading a frost with its content (3.2), because there the blurred backdrop has to
  become an image the control paints through its own opacity. It does **not** help with frost inside a
  translucent ancestor (3.1): a capture of the device inside a layer captures the layer's offscreen, which
  is the surface the backdrop filter already sees. That second claim is argued from what a layer is, not
  measured. The one other legitimate use of capture is a window-level blur, which is what
  `Win32MenuWindow` already does. That code used to carry two comments claiming Skia ignores an image
  filter on the paint handed to `DrawImage`; both have since been corrected, because
  `DrawImage(image, x, y, sampling, paintWithImageFilter)` does apply the filter on 4.154, and all five
  overload forms translate correctly, including under a `SaveLayer`. The `SaveLayer` construction there is
  left exactly as it is - it is correct, and replacing it with a direct filtered `DrawImage` is a rendering
  change with no test behind it, which is a separate job from this note.
- **The `Opacity` stacking as a construction.** That a frost layer with a `saveLayer` inside it renders as
  3.2 predicts - frost at full strength, subtree faded into it - follows from the chosen order and from the
  measured behaviour of each half, but the stacked construction itself is not one the spike measured. It is
  the only thing about `Opacity` on a frosted control that is genuinely unknown; the fade behaviour is not.
- **Fading a frost in v1.** Not built. 3.2 records why it cannot be done with the layer construction and
  that the capture path would do it, at its measured 4-5x cost.
- **The VDOM attribute mapping.** The property must be settable through VDOM when that layer lands, and
  the shape it needs - a per-render description compared by value, with the setter deciding that nothing
  changed - is already this API (2.3). What is deferred is the attribute name and whether a shorthand
  string maps to a `BackdropBlur`, which are decisions for that layer rather than for this one.
- **Skia's native allocation.** Process-level peak came out at 28-51 MiB, which is not credible for a
  468 KiB layer plus a 781 KiB filter region and is almost certainly allocator growth I could not
  attribute. The allocation figures above are derived from the geometry; the timings are measured.

## 9. Open questions

1. **Does "input is the whole device" survive on GPU backends?** Everything in section 3 rests on it. If it
   does not, the fallback is capture-and-blur at 4-5x cost, and the question becomes whether that cost is
   acceptable for a UI primitive at all.
2. **Should the local clause in 4.1 widen to the whole client rect, or is there a cheaper correct set?**
   Measured: nothing smaller than the card is exact on raster. Untested: whether that is because of the
   filter's input or because of the card's own content, and therefore whether a capture-based
   implementation could do better for very large cards.
3. **Is `ceil(3 sigma)` the right trigger radius, or should it track the measured visible reach?** The
   wider radius is safe and free here, but it is 7 px wider than needed at sigma 16 (48 against a measured
   reach of 41), and at 60 fps with many frosted controls that margin is paid in repainted pixels.
4. **Does a frost layer containing the subtree's `saveLayer` render exactly as 3.2 predicts?** The fade
   behaviour follows from the order and is what the guidance and the XML docs state; what is unmeasured is
   the stacked construction itself, since the spike never put a `saveLayer` inside a frost layer. If it
   differs, what changes is the guidance and not the ordering.
5. **Do the numbers hold for text-heavy frost?** Every test backdrop was a flat pattern plus one moving
   block. A frosted toolbar over a scrolling list of text was not measured, and text is the hardest
   backdrop to judge by eye - the visible reach of a blur is exactly what a blur is expected to remove.
