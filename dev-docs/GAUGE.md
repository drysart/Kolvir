# Gauge - design note

Status: **nothing here is built.** This note was written against a reference image whose geometry was
measured rather than guessed, and it records the decisions taken from those measurements. It is the
specification the implementation has to meet: the API, the geometry, the colour arithmetic and the
tests in section 11 are agreed, not proposals. Section 12 is what is deliberately out of this version
and section 13 is the two details the implementer decides.

File and line references describe `src/core/Kolvir` at `0281c77`. Where a section is an argument rather
than a decision it says so.

The whole design is one value on one arc:

| | decision |
|---|---|
| shape | a track for the whole sweep, a fill for the part reached, the value as text centred in the cavity |
| angles | Skia's convention, in degrees: 0 is 3 o'clock, positive is clockwise. No conversion layer |
| thickness | a fraction of the outer radius, default 0.4 - not a pixel width |
| colour | a stop collection sampled at the current fill, then painted as **one flat colour** |
| interpolation | perceptual, in OKLab, published as `ColorRamp.Lerp` in `Kolvir` |
| readout | `Percent` through `ValueFormat`, never `Text` |
| animation | `ValueDuration` / `ValueEasing` in `Kolvir.Feature.Animations`, state in a weak table |
| input | none: no focus, no tab stop, no timer, no per-frame work |
| cost | rung 1 of [FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) section 4 |

## 1. What this is, and why it is a control

A gauge shows one value on a circular arc: a track for the whole sweep, a value arc for the filled
part, and the current value as text centred in the cavity inside the arc. It is a readout in the same
sense `ProgressBar` is one - an application assigns a value and the control draws it. There is no
input, no focus, no tab stop and no timer, so an idle dashboard containing a hundred of them runs
nothing.

**It is a control, and it is not the `Charts` project.** That distinction is the reason this note
exists as a separate decision rather than as a line in `CONTROLS-TODO.md` section 4.3, where `Charts`
is recorded as wanted but undecided. A gauge draws one value on one arc from three numbers an
application already has: `Minimum`, `Maximum` and `Value`. It has no axes, no scales across a domain,
no series, no hit-testing and no data model. Every one of those absences is what makes `Charts` a
project - an axis is a layout problem, a scale is a numeric one, a series is a data-shape one, and
hit-testing is a second geometry on top of the first. None of them is present here, so `Charts` stays
undecided and this ships.

That is also why the note is not a plan for charts with the charts removed. The rounding that would
make a gauge a degenerate chart is exactly the part that is missing: there is no domain to place a
tick on, because there is no axis to place it against.

The control meets what [CONTROLS-TODO.md](CONTROLS-TODO.md) section 2 asks, and the sections below are
where: it derives from `Control` and holds no platform code (2.1, 9), it measures its own text and sets
`AutoSize`, `TabStop`, `Focusable` and `MinimumSize` in its constructor (9), it reads every colour from
`Theme` at call time so a palette swap recolours a live gauge with no rebuild (6.1), its events come in
`AddXxxHandler` / `RemoveXxxHandler` pairs (2.1), it runs no timer at all (9), and the change that
implements it carries the demo page and the tests this note specifies (11). The pull request that
builds it names the rung, which section 10 already argues.

It is deliberately not a mode on an existing control:

- **Not `BusyIndicator`.** The spinner is always a circle and centres it in the shorter side of
  whatever rectangle it is given (`BusyIndicator.cs:135`). A gauge has a true intrinsic proportion
  (3), so the spinner's fit rule is the wrong rule, not a rule to be extended with a flag.
- **Not `ProgressBar` rotated.** A bar is a horizontal band inside a rounded frame whose preferred
  height is a constant; a gauge's preferred size is derived from its readout and its frame is a band.
  Sharing the filling would share almost nothing.

## 2. API

### 2.1 The control

```csharp
public class Gauge : Control
{
    public Gauge();

    public float Minimum { get; set; }   // 0
    public float Maximum { get; set; }   // 100
    public float Value   { get; set; }   // clamped to the range
    public float Percent { get; set; }   // 0..1, clamped; NaN throws
    public void Increment(float delta);

    public float ThicknessRatio { get; set; }   // 0.4
    public float StartAngle { get; set; }       // 180
    public float SweepAngle { get; set; }       // 180

    public IReadOnlyCollection<Union<SKColor, ThemeColor>> ArcColor { get; set; }
    public Union<SKColor, ThemeColor> TrackColor { get; set; }
    public SKColor ArcColorAt(float percent);
    public IDisposable AddArcColorCalculateHandler(ArcColorCalculateHandler handler);
    public void RemoveArcColorCalculateHandler(ArcColorCalculateHandler handler);

    public bool   ShowValue   { get; set; }   // true
    public string ValueFormat { get; set; }   // "{0:0}%"
    public string ValueText   { get; }

    public IDisposable AddValueChangedHandler(Action<object> handler);
    public void RemoveValueChangedHandler(Action<object> handler);
}

public delegate SKColor ArcColorCalculateHandler(object sender, float percent);
```

`Value` and `Percent` are two properties because they are two different numbers: the target and the
fraction drawn. Section 7 is the rule between them, and it is `Expander`'s rule, not a new one.

Every setter invalidates (9). `Percent` rejects NaN rather than clamping it: `Math.Clamp` returns NaN
unchanged, so a clamped NaN would sail through as a fraction and paint an arc of indeterminate length.

The class remarks must say in as many words that **`Text` is not read by the gauge**. `Text` is
inherited from `Control`, it is inert here, and an inherited property that silently does nothing is
exactly the sort of thing a developer sets and then wonders about. The readout is `Percent` formatted
through `ValueFormat` (5).

### 2.2 The geometry value

```csharp
internal readonly record struct GaugeGeometry(SKPoint Center, float Radius, float Thickness, SKRect Bounds)
{
    internal static GaugeGeometry Fit(SKRect content, float startAngle, float sweepAngle, float thicknessRatio);
}
```

The fitting arithmetic (4.3) is the part of this control most worth testing without a canvas: every
box in section 4.2 is a number a test can assert, and none of them needs a surface, a host or a font.
That is the same reason `BusyIndicator.RingBounds` is an `internal static` returning a rectangle
(`BusyIndicator.cs:152`) rather than a block inside `OnPaint`.

`Center` is the arc's centre, `Radius` the outer radius, `Thickness` the band, and `Bounds` the tight
box of the drawn shape - not the content rectangle, which is usually larger.

### 2.3 `ColorRamp`, the public colour lerp

```csharp
namespace Kolvir;

/// <summary>
/// Blends colours in OKLab: interpolation that keeps lightness and chroma where a reader expects
/// them, rather than darkening the middle of a ramp the way a straight sRGB blend does.
/// </summary>
public static class ColorRamp
{
    public static SKColor Lerp(SKColor from, SKColor to, float t);
    internal static SKColor At(IReadOnlyList<SKColor> stops, float t);
}
```

**`Lerp` is public API**, and the reason is not testability: mixing two colours in a perceptual space
is a question any application with a ramp, a border or a theme eventually asks, and it is arithmetic
that goes subtly wrong when each caller writes it themselves - section 6.3 is what "subtly wrong"
costs, measured. A library that already owns the sRGB blend in a feature package and the OKLab blend
in core should own the OKLab one somewhere an application can call, rather than leaving every caller
to inherit the mistake or to paste the conversion matrices.

Being public carries the obligations of a public surface: full XML documentation on the type and on
`Lerp`, with the summary's **first sentence naming the space** - OKLab, perceptual - because a reader
must not have to infer it from the body, and because `CS1591` is an error in the shipping projects.

`At` stays `internal`. Multi-stop spacing - N stops at `i / (N - 1)` - is the gauge's own rule, and
publishing it would freeze a decision nothing else has asked for. `Lerp` is the part with general
value; `At` is the part with one caller. Keeping both in `src/core/Kolvir/Core/` also leaves both
directly testable, which is a consequence of the placement rather than the argument for it.

**The name collision is a stated hazard, not an accident.** `Kolvir.Feature.Animations` already
exposes `Interpolation.Lerp(SKColor, SKColor, double)`, which is sRGB (`Interpolation.cs:54`). After
this work the library has two public colour lerps with near-identical signatures, in different
assemblies, in different spaces. A caller can pick the wrong one and get a plausible-looking wrong
result - a muddy midpoint where they expected a clean one, or a crisp one where every other blended
colour in the tree is muddy.

The split is deliberate and the two doc comments have to say so, each naming its own space and
cross-referencing the other:

- **`ColorRamp.Lerp` is for a spatial mix** - one colour placed on a surface: a ramp, a gradient stop,
  a border, a theme roll. The result is looked at, so it is chosen to look right.
- **`Interpolation.Lerp(SKColor)` is for a temporal transition** - a colour moving across frames of an
  animation, where sRGB is what CSS transitions do and where the intermediate frames are not a
  designed ramp. The result is a moment, not a colour anyone designed.

A spatial mix and a temporal transition are different questions and get different answers. If the two
ever prove confusing in practice, the fix is to route the animation overload through `ColorRamp` -
which is a behaviour change to every existing animated colour, so it is recorded as a decision to make
later rather than made here.

### 2.4 The animation extension

In `Kolvir.Feature.Animations`, following `ExpanderAnimationExtensions` exactly:

```csharp
public static class GaugeAnimationExtensions
{
    extension(Gauge gauge)
    {
        public TimeSpan? ValueDuration { get; set; }             // null = snap
        public Func<double, double>? ValueEasing { get; set; }   // null = the package default
    }
}
```

backed by an `internal sealed class GaugeAnimationState` held in a
`ConditionalWeakTable<Gauge, GaugeAnimationState>`. Section 8 is the mechanism.

## 3. The measured design

The target appearance was measured from a reference image - 280x154, pure black background - rather
than guessed. Every number in this note comes from that measurement; nothing here is a figure chosen
because it looked plausible.

The table is in **image pixel coordinates**: the band spans x 51..233 and y 47..138, so its centre is
(142, 138) and its outer radius is 91. Nothing in the table is in box-local or content coordinates,
which is what makes the fill row checkable against the geometry instead of only readable.

| Quantity | Measured | Implied |
|---|---|---|
| arc band box | 183 x 92 | aspect 1.99:1 |
| outer radius | 91 px | |
| band thickness | 37 px | 0.407 x outer radius |
| mid / inner radius | 73 / 54 px | |
| 64% fill ends at | outer corner x = 181 | 115.2 deg from the left end |
| colours | arc `#FF7704`, track `#535353`, text `#E1E1E1` | literal application colours, not palette roles |
| title ink | y 20..42 | |
| readout ink | y 106..129 | |

**The fill row was checked against the geometry, not merely read off it.** 64% of 180 deg is 115.2 deg
from the left end, so the fill's outer corner is at

```
end angle   = 180 + (0.64 x 180) = 295.2 deg
x           = 142 + 91 x cos(295.2) = 180.75
y           = 138 + 91 x sin(295.2) =  55.66
```

which is x = 181 to the pixel, against a measured orange maximum of 181. The other two extremes of the
same sample corroborate the frame: the orange minimum x of 51 is the outer corner at the start angle
(142 - 91), and the orange minimum y of 47 is 138 - 91, the band's top at the 270 deg cardinal. The
same point reads as 130.25 in box-local coordinates (91.5 + 91 x cos 295.2 with a 183-wide box), which
is why the frame is stated above rather than left to the reader: 181 and 130 are the same corner, and
a specification that records a measurement without the check behind it invites the next reader to
derive a contradiction that is not there.

Three of those readings decided the design.

**The aspect is the load-bearing one.** For a 180 deg arc drawn as a band with butt ends, the bounding
box is **exactly 2:1 at any thickness**: with r the arc's mid radius, width = 2r + t and height =
r + t/2, because the band adds t/2 on each side across and t/2 on the outside only down. The ratio is
`(2r + t) / (r + t/2)`, which is 2 for every t. The measured figure says the same thing in its own
numbers: 2 x 91 = 182 and 1 x 91 = 91 against 183 x 92 measured, the extra pixel in each direction
being the antialiased edge.

So a gauge has a true intrinsic proportion, and that is what makes section 9's preferred size a
one-line rule instead of two special cases. It is also the sharpest difference from `BusyIndicator`,
which centres a circle in the shorter side of its rectangle and therefore has no proportion of its
own: the gauge must not be described as being fitted the way the spinner is.

**The thickness is a third of the picture and reads as a ratio, not a width.** 37 / 91 = 0.407, which
is where the 0.4 default comes from (4.4).

**The colours are the application's.** `#FF7704` on `#535353` is a monitoring dashboard's palette, not
Kolvir's; the library default is a themed single stop (6.1) and the reference look is what the demo
page configures (11.2).

The two ink rows are page composition rather than control geometry: they say where the title and the
readout sat in the reference, and the readout's 23 px of ink is what a 32 px readout actually
occupies. They do not imply padding - the control takes none (9).

## 4. Geometry

### 4.1 Angles

`StartAngle` and `SweepAngle` are degrees and follow **Skia's convention exactly**: 0 is 3 o'clock and
positive is clockwise, because that is what `SKCanvas.DrawArc` takes and what `BusyIndicator` already
assumes (`BusyIndicator.cs:213` draws `_phase * 360f, 270f`). There is no conversion layer and no
second convention anywhere in the library: a number an application writes on `StartAngle` is the same
number it would pass to Skia, which means a developer can bring a `DrawArc` call with them and it
works.

`StartAngle` normalises mod 360, so `540` and `-180` are both 180 and none of them is a special case in
the bounds arithmetic.

A negative `SweepAngle` sweeps anticlockwise, and the fill grows from the other end - so a gauge with
`180 / -180` is the same shape as `0 / 180`, filled from the right instead of the left. Nothing else
changes: 4.2 normalises the sign before it does anything, and the corner set is identical either way.

`|SweepAngle| > 360` throws `ArgumentOutOfRangeException` rather than clamping. A 400 deg gauge is a
caller error, and squaring it off at 360 silently is the kind of trap worth refusing: the control
would draw something plausible and the bug would be a percentage that never quite matches the arc.

The two shapes worth naming, because a caller will want them:

| shape | `StartAngle` | `SweepAngle` |
|---|---|---|
| semicircle (default) | 180 | 180 |
| three-quarter | 135 | 270 |

135 is not arbitrary: a three-quarter gauge opens at the bottom, symmetric about straight down, so the
sweep starts 45 deg before the left horizontal and ends 45 deg after the right one.

### 4.2 The bounds of an annular sector

The drawn shape is an annular sector: the points whose radius is between `R_out - t` and `R_out` and
whose angle is inside the sweep, with radial butt ends. Its tight bounding box is the union of

- the four corner points - both ends, both radii;
- `R_out` in each of the four cardinal directions the sweep actually crosses.

The four boxes this produces are why one rule replaces two special cases, and they are what the tests
assert:

| sweep | box | because |
|---|---|---|
| 180 deg from 180 | `2R : 1R` | the horizontals (180 and 0) give `+-R_out` across, the 270 deg cardinal gives `-R_out` up, and the ends sit at y = 0 |
| 270 deg from 135 | `1.17:1` | 180, 270 and 0 are all crossed, so x is `+-R_out` and y runs from `-R_out` to `sin(45) x R_out` |
| 90 deg | `1:1` | two cardinals, both of them ends: the box is the quadrant, so the arc's centre is **on a corner of its own box** |
| 360 deg | `1:1` | a full ring: the cardinals are crossed everywhere, and the corners contribute nothing |

**The three-quarter gauge is 1.17:1, not square.** The width is `2 x R_out`; the height is
`R_out x (1 + sin 45) = 1.707 x R_out`. It is tempting to assume that a sweep which covers three
quarters of the circle gives a square box, and it does not: the opening at the bottom is why. The exact
figure, for a test that wants it, is `2 / (1 + sin 45)`.

The 90 deg row is the one that shapes the readout (5) and the centring rule (4.3): an arc whose centre
sits on a corner of its own box cannot be placed by centring its centre.

### 4.3 Fitting

Because `t = ratio x R_out` and `R_in = R_out x (1 - ratio)`, every coordinate in the box above is
proportional to `R_out` - the box is linear in the radius. Fitting is therefore a division and not an
iteration: measure the box once at `R_out = 1`, call its width `bx` and its height `by`, and

```
R_out = min(content.Width / bx, content.Height / by)
bounds size = (bx x R_out, by x R_out)
```

Then translate so that **the box** is centred in the content rectangle, not the arc's centre. That
distinction is the whole of this paragraph: a 90 deg arc's centre is a corner of its box, so centring
the centre puts the visible shape hard against one side of the content rect. Centring the box is one
subtraction and is right for every sweep, including the semicircle where the two happen to coincide
horizontally and differ by half the height.

One box function therefore serves measurement, painting, the readout and the tests: `GaugeGeometry.Fit`
(2.2) computes the radius, the thickness and the bounds, and everything else reads it.

### 4.4 Thickness

`ThicknessRatio` is a fraction of the outer radius, not a pixel width, and that is deliberate.
`BusyIndicator.Thickness` is in logical pixels (`BusyIndicator.cs:77`), and a fixed 12 px band on a
400 px gauge is a different design from the same band on a 160 px gauge - the ring becomes a hairline
exactly where the control is most prominent. A ratio means one setting scales the whole control,
which is what a gauge in a dashboard wants.

It throws outside `(0, 1]`. At 1 the hole closes: `R_in` is 0, the inner corner points collapse onto
the centre, and the arc is still a band with a 2:1 box and no NaN anywhere - so the top of the range is
a legitimate setting rather than a boundary to guard against. The paint path's band is the same
stroke: `t` wide, centred on the mid radius, which is why `R_out = R_mid + t/2` and why the box
argument in 4.2 and the `DrawArc` call in 9 agree about where the band is.

## 5. The readout

The value text is centred in **the inner disc's bounding box intersected with the arc's box**. For the
semicircle that is the measured 108 x 54 cavity: the inner disc is 108 across, and the arc's box cuts
it at the horizontal diameter. For a 270 deg gauge the intersection is the full inner square, so the
number sits on the centre of the circle with the opening below it.

Intersecting with the arc's box rather than with the content rectangle is what stops the number
sliding around when the control is given more room than its arc needs. The readout is anchored to the
shape, not to the space around it, so a gauge stretched into a wide cell keeps its number where the
design put it.

The formatted number is the value the current fraction corresponds to:

```
shown = Minimum + Percent x (Maximum - Minimum)
ValueText = string.Format(ValueFormat, shown)
```

which equals `Value` except while something is driving `Percent` (7) - and that is what makes the
number count up during an animation (8) instead of jumping to its target on the first frame.

The default `"{0:0}%"` therefore produces `64%` on the default 0..100 range with no configuration, and
a developer who wants no percent sign sets `"{0:0}"`. `ValueFormat` is a composite format string and
nothing more: no units, no prefix, no culture decision of the control's own, because `string.Format`
already takes the caller's culture and a format string is the whole of what a caller needs to say.

The readout uses `Control.MeasureText` / `Control.DrawText`, so `TextBoxSpec` and `LineHeight` apply to
it for free - the same pair every other text-drawing control uses, and the reason a gauge cannot
measure with one trim and paint with another. That structural point is
[TEXT-BOX.md](TEXT-BOX.md) section 5 and it is not re-derived here: a control that calls the
protected helpers reads the properties in one place per operation, and a control that calls
`TextRenderer` directly can drift.

`ShowValue = false` hides the readout. Neither `ShowValue` nor `ValueFormat` is required for the other
to work; a gauge with a format set and the value hidden formats nothing it does not draw.

## 6. Colour

### 6.1 Stops

`ArcColor` is a collection of stops:

| count | meaning |
|---|---|
| 1 | a flat colour |
| 2 | the two ends of a ramp |
| N | N equally spaced positions, at `i / (N - 1)` across the fill |

The default is a single `ThemeColor.Accent` stop, so an unconfigured gauge is flat and themed. An
empty collection throws: it is a caller that has nothing to say and no sensible default to fall back
on, and a silent fallback to the theme would hide the mistake.

The setter **snapshots into a private array**. A caller that assigns a `List<>` and then mutates it
would otherwise change the gauge's appearance with no repaint and no measure invalidation - a
stale-pixel bug with nothing to trigger the fix. Snapshotting costs one allocation on set and none on
paint, which is the right side of that trade for a property assigned at construction and read sixty
times a second.

`ThemeColor` stops resolve through `Theme.ColorOf` **at call time**, so a palette swap recolours a live
gauge with no rebuild. That is the rule [CONTROLS-TODO.md](CONTROLS-TODO.md) section 2 states for every
control, and it is the reason the default is a role rather than a literal.

### 6.2 One flat colour, sampled

**The arc is always painted as a single flat colour, and that colour is the ramp sampled at the
current fill.** At 64% with stops `[green, red]`, every pixel of the filled arc is one colour: the
perceptual interpolation 64% of the way from green to red. It is not a gradient swept along the arc.

Two reasons, and the second is the one that decided it:

- **It is what makes the calculate handler coherent.** The handler returns one `SKColor` (6.5). If the
  arc were a gradient, that return value would have nowhere to go, and the handler would have to be a
  function returning a stop collection - which is a different, allocation-heavy API for the same
  question.
- **It is what a gauge is for.** The fill's colour is a state readout: the gauge is amber because the
  reading is amber. A gradient along the arc says nothing an application asked it to say, and it
  makes the colour at the fill's end depend on how far along the fill is rather than on what the
  reading is.

It is also the cheaper decision, which is a consequence rather than the reason: a gradient along the
arc would need an `SKShader` per paint and something to key a cache on. A flat colour needs an array
of resolved stops and a cube root.

`TrackColor` stays a scalar `Union<SKColor, ThemeColor>`. Only the fill has stops; the unfilled
remainder is one colour, and giving it a collection too would be a second, smaller feature nobody has
asked for.

### 6.3 OKLab, and what the alternatives cost

Interpolation is perceptual, in OKLab: lerp L, a and b linearly, which is what CSS
`color-mix(in oklab)` does. Measured on `#22C55E` -> `#EF4444`, which is why this matters:

| position | sRGB lerp | OKLab lerp |
|---|---|---|
| 0.25 | #55A558 | #87AE57 |
| 0.50 | #888451 | #B49351 |
| 0.64 | #A5724D | #C8824D |
| 0.75 | #BC644A | #D5734A |

The endpoints have OKLab lightness 0.7227 (green) and 0.6368 (red), mean 0.6798. The sRGB midpoint's
lightness is **0.6044 - below both endpoints**, which is the muddy olive: a straight sRGB ramp goes
dark in the middle, and its chroma collapses to 0.0708 against endpoint chromas of 0.192 and 0.208. A
green-to-red ramp blended in sRGB therefore spends its middle saying "nothing in particular". The
OKLab midpoint is 0.6796 - the arithmetic mean of the endpoints, to four decimal places - so the ramp
keeps the lightness it has at both ends.

Pure `#00C000` -> `#FF0000` shows it more starkly: sRGB gives `#806000` (dark brown) where OKLab gives
`#BC8A00` (clear amber). A traffic-light gauge is exactly the case where that difference is the
difference between a control that reads and one that does not.

The alternatives, and why they were not taken:

- **OKLCH** keeps chroma up between distant stops, which sounds strictly better and is not: it chooses
  a hue path for you. That is right for blending one colour toward another - a hover state, a fade -
  and wrong for a ramp a designer drew, where the hue at 50% is the designer's decision and the
  library silently overriding it is a bug with good intentions.
- **CIELAB** is the classic answer and has the blue-purple hue shift that OKLab exists to avoid. A
  ramp through blue is common enough in a gauge that the shift would be the first thing an application
  reported.

### 6.4 Alpha and clipping

Alpha interpolates linearly in straight, non-premultiplied alpha regardless of space, matching CSS.
Space affects where a colour sits, not how much of it there is.

Out-of-sRGB results are **clipped per channel** after conversion rather than chroma-reduced. That is a
limitation and it is stated as one: it only matters for extreme pairs like blue -> yellow, where a
perceptual path leaves the gamut between the endpoints; the path is then the straight line in RGB
clipped to the cube, which is duller than a chroma-reduced path would be but is what every browser
does with the same pair by default.

### 6.5 The calculate handler

```csharp
public delegate SKColor ArcColorCalculateHandler(object sender, float percent);
```

`AddArcColorCalculateHandler` / `RemoveArcColorCalculateHandler` take one of these; it receives the
gauge's current fill as a `float` percent and returns the `SKColor` to use. A handler that wants the
ramp's colour calls `ArcColorAt`, which is why both exist: the control answers for its own collection,
and `ColorRamp.Lerp` answers for two colours.

**No event-args class, deliberately.** An args object built per paint is an allocation sixty times a
second; a cached mutable one is a subtle "only valid during the call" contract that a handler storing
it will get wrong. Two parameters give the handler exactly what it needs - who sent it and what the
fill is - allocate nothing, and need no discipline from the caller.

When a handler is registered the collection is not consulted at all: the handler is the authority, and
a gauge that consults both would have an ordering rule nobody could remember. If several are
registered the multicast's **last** return wins, which is what `Delegate.Invoke` already does - so the
implementation invokes the delegate once and takes the value, rather than looping and inventing a
precedence.

`ArcColorAt` still reports the collection's colour with a handler installed, because it is a pure
function of the collection. It answers "what would the ramp say", not "what will be painted", and the
two are different questions once a handler is registered.

### 6.6 Two things this gives up

**`InheritedValue` drops out of `ArcColor`.** A collection cannot inherit piecemeal, so per-parent
colour inheritance on this property is genuinely gone rather than deferred - the union stops at two
members. `ThemeColor.Foreground` is the themeable replacement: an arc that used to pick up its
parent's foreground now says so by naming the role, which also survives the palette swap that
inheritance did.

That is worth stating rather than sliding past, because the union is the library's idiom for
inheritance and a developer who has used `Union<SKColor, ThemeColor, InheritedValue>` on
`PlaceholderColor` (`Image.cs:214`) will expect the third arm.

**The track stays a scalar.** Covered in 6.2; repeated here because it is the asymmetry a reader
notices first.

## 7. Value versus Percent

`Value` is the target. `Percent` is the visual fraction the arc and the readout are drawn from. They
agree except while something drives `Percent` - which is the same sentence `Expander` uses for
`IsExpanded` and `ExpandProgress`, and this is deliberately that pattern rather than a new one.

The `Value` setter:

1. clamps and commits the new value;
2. clears a `_percentSteered` flag and raises `AddValueChangedHandler`;
3. only if nothing steered it, sets `Percent` from `Value`.

The `Percent` setter sets `_percentSteered = true` **before** its own early-out, because a driver that
wants the transition held where it is assigns the value the control already has, and that has to count
as taking over just as much as a move would. `Expander.ExpandProgress` documents this exact reason and
`Expander.IsExpanded` carries the matching flag (`Expander.cs:161` and the comment at
`Expander.cs:223`); the two files are the precedent for both halves, and the gauge copies their order
rather than inventing one:

- the change handler is raised **before** the fraction follows it, so a handler can take the
  transition over;
- the assignment the control makes afterwards stands down because the flag says something else wrote.

`Value`, `Percent`, `Minimum`, `Maximum` and `Increment` also follow `ProgressBar`'s semantics exactly:
`Value` is clamped to the range as ordered (`MathF.Min`/`MathF.Max`, so an inverted range still has a
valid value), a zero-width or inverted range reads as 0 percent, and `Increment` adds its delta
through `Value` so it clamps like any other assignment. A developer who knows the progress bar knows
the gauge.

## 8. The animations package

`GaugeAnimationState` mirrors `ExpanderAnimationState` in every mechanism, and this section says so
rather than re-deriving it. The mechanism, once:

- the state sits beside the control in a `ConditionalWeakTable<Gauge, GaugeAnimationState>`, so a gauge
  that never opted in has no entry and carries no fields for one;
- it wires itself to `gauge.AddValueChangedHandler` on creation and adds nothing to the control;
- on a change it holds `Percent` where it is by assigning the value it already has - which is what
  section 7's flag reads as taking the transition over - and then drives it to its target a frame at a
  time through one `AnimationSet`;
- each transition is `ValueAnimation.Create(fromPercent, toPercent, duration, p => gauge.Percent = (float)p, easing: ...)`.

Everything the expander does about *when* to start, stop and settle is the same code. What differs:

- **`ValueDuration` null, the default, means snap**, exactly as `ExpandDuration` does. Zero is allowed
  and means "go straight there" through the same path.
- **`ValueEasing` null means the package default, `Easing.EaseOutQuad`** - a gauge that arrives
  quickly and settles reads better than one that eases in. A gauge usually moves because the thing it
  measures moved, and the eye wants the new number rather than a performance of arriving at it. This
  differs from `Expander`, which hardcodes `EaseInOutQuad`: the ease is the one decision here that is
  about feel rather than mechanism, and it is one word to change if the feel is wrong.
- **Every way out reconciles.** The last frame lands exactly on the target, removing the duration
  mid-flight settles the gauge, and no registered scheduler settles it immediately rather than leaving
  it frozen mid-flight. An application that never called `AddAnimations()` snaps.
- **Changing `ValueEasing` mid-flight affects the next transition**, not the current one - matching how
  a duration change treats an in-flight fold, rather than restarting the current transition from its
  eased position with a different curve.
- **The displayed number counts up during the animation**, because the readout derives from `Percent`
  (5). That is intended and worth stating: it is the reason `Percent` is public rather than an
  implementation detail of the paint.

## 9. Measure, invalidation and paint

Preferred size is derived from the readout, so the number fits its cavity with air around it. The
inner radius is one and a half line heights, the outer radius follows from the thickness ratio, and
the preferred size is the same bounds function the paint path uses:

```
R_in  = 1.5 x lineHeight
R_out = R_in / (1 - ratio)
preferred = (bx x R_out, by x R_out)          // bx, by from 4.3
```

For the semicircle at the default ratio that is `(5 x lineHeight, 2.5 x lineHeight)`, which is 4.2's
2:1 box with `R_out = 2.5 x lineHeight` substituted into it. At the reference design's implied line
box of 38 px - 190 / 5, read back from the design this rule is supposed to reproduce - the rule gives
190 x 95 against the measured 183 x 92: **within 4% of the reference, which is the best evidence
available that the rule is right rather than convenient.** A 270 deg gauge sizes to 190 x 162.

`AutoSize` is true by default, since the control measures its own text; a dashboard that assigns `Size`
turns it off and the 2:1 fit takes over. `MinimumSize` is 2:1, `TabStop` and `Focusable` are false, and
no padding is taken for a frame - the arc *is* the control.

Every setter calls `Invalidate()`, which clears the measure epoch and the paint area together:
`Value` and `Percent` change the readout, so they change the preferred size rather than only the
pixels. **Nothing here is paint-only**, which is the contrast worth drawing with the backdrop filter,
whose invalidation is deliberately paint-only because a frost has no height
([BACKDROP-FILTER.md](BACKDROP-FILTER.md) section 4). A gauge with `AutoSize` on is the opposite case,
and the setter that invalidates only paint would leave a stale measurement behind it.

Paint is the track then the fill, both one stroked `SKCanvas.DrawArc` with `SKStrokeCap.Butt`, which is
what produces the radial cut at the fill end in the reference image rather than a square or round end.
No timer, no state, no per-frame work: an idle dashboard runs nothing. The paint path allocates
nothing either - the stop array is snapshotted on set (6.1), the handler is invoked directly (6.5), and
`ColorRamp` returns a struct.

## 10. Cost

The control sits on **rung 1** of [FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) section 4: it
derives from `Control`, nothing always-retained names it, and its enums, geometry, ramp and handler are
reached only when an application constructs one. It cannot sit lower, because rung 1 is the lowest
rung.

The expected `Kolvir.Minimal` fixture delta is therefore **zero or one 512-byte image step**, to be
measured with section 8's command from build roots of equal length before the implementation pull
request quotes it. **No number is quoted in this note**, because nothing is implemented yet and a
figure invented now would be folklore by the time it mattered.

Publishing `ColorRamp` does not change that, and the distinction is worth recording: a public type that
nothing always-retained names is trimmed exactly like an internal one, and an application that never
calls `Lerp` contains none of it. `CS1591` obligations are documentation, not code.

The animation half is rung 3 in its own package by construction, the same construction that made
`Kolvir.Feature.Animations` a measured zero for applications that do not reference it.

The handler delegate and the colour ramp allocate nothing on the paint path, which is the only place
this control does work at all.

## 11. What the implementation must carry

### 11.1 Tests

In `tests/core/Kolvir.Tests`, these are the acceptance criteria:

- `Value` clamping, `Percent` for a zero-width and for an inverted range, `Increment`.
- `ValueText` for the default format, a custom format, and `ShowValue = false`.
- `GaugeGeometry.Fit`:
  - exactly 2:1 for the default semicircle, from a wide rect and from a tall rect;
  - 1.17:1 for 270 deg from 135 deg, and explicitly **not** square;
  - a 90 deg arc whose centre lands on its box's corner;
  - a negative sweep mirroring the positive one's box;
  - 360 deg as a ring;
  - `ratio = 1` collapsing the inner radius with no NaN;
  - the box centred in the content rect for an asymmetric sweep.
- `ColorRamp.At`: exact at each stop, piecewise between them, clamped outside 0..1, and single stop
  flat.
- The invariant that makes perceptual interpolation testable without pinning rounding: the midpoint's
  OKLab lightness equals the mean of the endpoints' to within 0.002. sRGB interpolation violates this
  by 0.075 (6.3), so the test fails if anyone reverts the space.
- A pinned exact value from 6.3's table, `#22C55E` -> `#EF4444` at 0.5 is `#B49351`, as a regression
  anchor - with a comment recording that the constant depends on the rounding convention used to
  encode back to sRGB (13).
- The handler overriding the collection, two handlers resolving to the last, removal restoring the
  collection, and `ArcColorAt` still reporting the collection with a handler installed.
- A headless raster asserting the fill's pixel colour at a sampled point matches the ramp, and that
  the track beyond it does not.
- The `Value`/`Percent` handover: a `ValueChanged` handler that assigns `Percent` during the raise
  suppresses the automatic follow.

In `Kolvir.Feature.Animations.Tests`:

- per-frame percent under a known easing;
- a mid-flight retarget starting from the current percent;
- settle on duration removal, with and without a scheduler;
- the count-up reflected in `ValueText`.

### 11.2 The demo page

`GaugePage.cs` reproducing the reference image - black background, `#FF7704` arc on `#535353` track,
32 px readout, a 183 x 92 arc - plus a row at 25 / 50 / 75 / 100 showing the ramp and the flat-fill
rule in one place, and one gauge driven by a `TrackBar` with a duration set. Registered in `DemoUi.cs`
with its own id.

### 11.3 Documentation

A guide section in the `Design` table and its own `###` section, as section 2 of `CONTROLS-TODO.md`
asks of every control, carrying the two things a developer would otherwise have to read this note for:
`Text` is not read, and the arc is one flat colour sampled from the ramp.

The class remarks on `Control.Text` are untouched; the note about `Text` being inert goes on `Gauge`
itself, where the control's own documentation is.

`ColorRamp` and `Interpolation.Lerp(SKColor)` each get a doc comment naming its space and
cross-referencing the other (2.3).

## 12. Not in this version

Each with its reason, so the decision is not re-litigated:

- **`ArcCap` rounding.** A round cap extends the bounding box by `t/2` along the tangent at each end, so
  the bounds function grows a term and the fit grows a case. The measured reference has radial cuts
  (3), so the default that matches the reference is the one to build first.
- **Needle or pointer styles.** A needle is a different drawing - a line or a triangle from the centre
  - with its own fit rule (the tip is at `R_in`, not `R_out`) and its own occlusion question against
  the readout. It is a second control's worth of decisions, not a property.
- **Tick marks and scale labels.** These are the axis this note exists to separate from `Charts`
  (1). A tick needs a position rule in *value* space and a collision rule for its label, which is
  precisely the scale work `Charts` has not decided.
- **Threshold bands as a separate visual.** A band is a second arc with its own start and end, which
  is another collection, another draw and another set of bounds. Colour by value is already covered by
  the ramp and the handler (6.2, 6.5), which is the need behind the request.
- **Indeterminate mode.** `BusyIndicator` is that control. Two controls that mean "something is
  happening" would be one too many.
- **VDOM attribute mapping.** The property must be settable through VDOM when that layer lands, and
  the note does not decide the attribute names or whether a shorthand string maps to a stop
  collection. That is a decision for the VDOM layer, like the backdrop filter's (BACKDROP-FILTER.md
  section 8).
- **RTL mirroring of the sweep.** Whether a sweep should run anticlockwise when the control is in an
  RTL tree is a question about the application's meaning, not the control's geometry - a gauge showing
  a temperature has no direction to mirror. Nothing here assumes otherwise: a mirrored gauge is
  `SweepAngle = -SweepAngle`, which already works.

## 13. Two details left open

Both are for whoever implements this, and both are cheap now and expensive later.

1. **The rounding convention for the ramp constants.** `#B49351` is what the OKLab round trip produces
   with one particular rule for encoding back to sRGB bytes - round-half-away-from-zero, as
   `Interpolation`'s private `Channel` already does. That rule has to be the explicit one in
   `ColorRamp.Lerp`, because the pinned regression value depends on it: a different convention moves
   the low bit and the test fails for no reason an implementer would guess. Pin the convention, then
   pin the value.

2. **`SKCanvas.DrawArc` at a sweep of exactly 360.** Whether Skia closes the ring at exactly 360 deg,
   or needs the sweep to exceed it, should be verified on raster before the 360 deg test is written
   rather than assumed from the documentation. If it does not close, the full ring is one
   `DrawCircle` in that one case - a branch in the paint path, not a change to the geometry, which is
   already correct for the ring (4.2).
