# Text-box trimming - design note

Status: **built for `Label`, `Button` and `ToggleControl`.** The properties live on `Control`, are not
inherited, and default to the value that changes nothing. `RichLabel`, `TextBox`, menus, tooltips, list
rows and every other control that draws text keep the full line box. This note records the decisions,
the arithmetic and the measurements behind them; section 10 is what is deliberately not built.

File and line references describe `src/core/Kolvir` at `54c5c24`. Where a section is an argument rather
than a decision it says so.

## 1. What this is, and why

A font's line box is ascender to descender, and it is bigger than the text it holds. At 16 px the six
faces every desktop has measure like this:

| family | ascent | descent | leading | line | ascent/line | cap | cap/ascent | x-height | cap-to-baseline box |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Segoe UI | 17.266 | 4.016 | 0.000 | 21.281 | 81.1% | 11.203 | 64.9% | 8.000 | 47.4% shorter |
| Arial | 14.484 | 3.391 | 0.523 | 18.398 | 78.7% | 11.461 | 79.1% | 8.297 | 37.7% shorter |
| Verdana | 16.086 | 3.359 | 0.000 | 19.445 | 82.7% | 11.633 | 72.3% | 8.727 | 40.2% shorter |
| Tahoma | 16.008 | 3.305 | 0.000 | 19.312 | 82.9% | 11.633 | 72.7% | 8.727 | 39.8% shorter |
| Consolas | 14.719 | 4.016 | 0.000 | 18.734 | 78.6% | 10.211 | 69.4% | 7.844 | 45.5% shorter |
| Times New Roman | 14.258 | 3.461 | 0.680 | 18.398 | 77.5% | 10.594 | 74.3% | 7.156 | 42.4% shorter |

Measured with `SKFont.Metrics` at 16 px on Windows 11 (`Microsoft Windows NT 10.0.26300.0`), which is
the same source `RealizedFont` reads; the numbers are the platform's, so a different file for the same
family name would measure differently. "Cap-to-baseline box" is the height of a one-line block trimmed
to the capitals, against the untrimmed one: **37.7% to 47.4% shorter**, on every face without
exception, because the ascender room is roughly a fifth of the line box and the descender another
fifth.

Two things follow, and the second one is the one that decided the shape of this feature.

**The ascent is 77-83% of the line height.** The room above the capitals is not an edge case; it is
most of the top half of the box, and a label that is five pixels from its neighbour visually is
measured as being fourteen pixels away when the neighbour's box starts at its own ascender.

**Leading is zero for four of the six.** Segoe UI, Verdana, Tahoma and Consolas ask for no leading at
all; Arial asks for 0.523 px at 16 px and Times New Roman 0.680. So the obvious lever - a
`line-height` that is smaller than the font's own - moves almost nothing on the faces people actually
use, and it moves the *interior* spacing rather than the outer edges in any case. The lever that works
is the edges: a cap-to-baseline block does not care how much leading the font asked for.

Cap height is 65-79% of the ascent, not a constant. Segoe UI, the Windows UI face, is the extreme case
at 64.9%; Arial is the outlier the other way at 79.1%. A trim is therefore a per-face saving, which is
exactly what the CSS edges express and a percentage would not.

## 2. API

```csharp
// Control, beside Font
public TextBoxSpec TextBoxSpec { get; set; } = TextBoxSpec.Normal;
public float?      LineHeight { get; set; }
```

Both properties sit on `Control`, not on `Label`, because a text-layout property any text-drawing
control can use belongs where `Font` is - the same argument that widened `ToolStripItem.Font` rather
than duplicating it. They are **not inherited**: a child does not trim because its parent does. Making
them inherited is the natural follow-on (the `FontOverride`/`InheritedFont` union already exists for the
one property that needs it) and is deliberately a separate change, because a trim explained by an
ancestor is a different feature from a trim asked for by one control.

Splitting the pair was considered and rejected: either is nearly meaningless alone. A trim without a
way to set the step gives a control whose lines are as tight as its font wants; a step without a trim
moves interior spacing while the outer edges stay put - which is the thing section 1 measured as not
being the lever.

The setter invalidates through the ordinary `Invalidate()`, guarded on value equality. That is the
opposite of `Control.BackdropFilter`, which invalidates paint only, and the difference is the point: a
trimmed box is a different **height**, so it has to clear the remembered measurement. An unchanged
assignment - which is what a Virtual DOM render makes on every pass - costs nothing.

`TextBoxSpec` is a `readonly struct` in its own file, in `namespace Kolvir`. **It cannot be called
`TextBox`**: that name is the text-entry control. **The property has the same name as its type** -
the two match, so `label.TextBoxSpec = "cap alphabetic"` reads as a declaration about a text box's
edges rather than as an assignment to the `TextBox` control, and nobody mistakes one for the other.
That is the C# "Color Color" case, a property named after its own type, and it compiles: member
access resolves by staticness, so inside `Control` the bare `TextBoxSpec` is the property
(`P:Kolvir.Control.TextBoxSpec`) while `TextBoxSpec.Normal` is the type's static
(`P:Kolvir.TextBoxSpec.Normal`). The renames that made the vocabulary match end to end changed no
behaviour: the type, the grammar, the defaults and the arithmetic are the ones this note describes.

It follows the repository's value-description conventions, the ones `ControlLength` and `Font` follow:

| member | why |
| --- | --- |
| `Equals(TextBoxSpec)` written by hand | the default struct equality is reflection-based, and this is a value a VDOM render assigns every pass |
| `==` / `!=` | the same pattern as `Thickness` and `SelectionPosition` |
| `implicit operator TextBoxSpec(string?)` | a declaration assigns from a string the way `Control.Width` assigns from `"50%"` |
| `TryParse(string?, out TextBoxSpec)` | the conversion cannot throw, so this is how a caller finds out a declaration was unreadable |
| `Normal`, `TrimAll` | the no-trim value, and `trim-both` with `auto` edges |
| `TrimKind`, `StartEdge`, `EndEdge` nested enums | the three parts the shorthand is made of |

The implicit conversion cannot throw because the strings flowing through it come from a render that may
be wrong, and because a CSS declaration that cannot be parsed is dropped rather than fatal. A malformed
string yields `Normal` - the value that changes nothing - so a typo shrinks nothing. `TryParse` reports
`false` beside it for the caller that has to know.

## 3. The grammar

Implemented verbatim from CSS Inline Layout:

```
text-box       = normal | <text-box-trim> || <text-box-edge>
text-box-trim  = none | trim-start | trim-end | trim-both
text-box-edge  = auto | <text-edge>
<text-edge>    = [text|cap|ex] [text|alphabetic]
```

Three details decide most of the implementation:

- **`normal` is the no-trim state, and `auto` is not.** `auto` is a trimmed *edge* meaning "the text
  edge", so an edge on its own implies `trim-both`. `"auto"` therefore drops the leading below the
  block, and `"normal"` is the word that leaves the box alone. This is the mistake the feature invites
  and it is in the XML documentation in as many words, in the type's remarks and on
  `Control.TextBoxSpec`.
- **An omitted trim is `trim-both`.** That is what makes a bare edge usable: `"cap alphabetic"` trims
  both ends and sets both edges in one declaration, with no second property to forget.
- **`||` is order-insensitive.** `"cap trim-both"` and `"trim-both cap"` are the same value, and the
  parser collects the trim wherever it appears and keeps the edge tokens in their own order.

The rest of the reading rules, all of them tested: an omitted edge is `auto` (= `text text`); a single
edge keyword that is the whole declaration is valid only as `text` (`"cap"` alone is unreadable,
`"text"` is `TrimAll`); once a trim is named, a lone start edge is enough (`"trim-start cap"` is
`trim-start cap text`); `alphabetic` is never valid on its own because it can only be the end slot;
parsing is case-insensitive and whitespace-separated, culture-invariant and allocation-light; null,
empty and whitespace are `normal` and read successfully.

One consequence worth stating because it looks like a bug: `"none cap alphabetic"` is a legal value with
edges that do nothing. The edges are kept and reported even when the trim leaves them unused, so the
value round-trips and can be switched to `trim-both` without losing them.

`ideographic` and `ideographic-ink` are part of the CSS edge grammar and are **not implemented**.
`SKFontMetrics` exposes no ideographic baseline, so there is no number to trim to on this renderer; a
declaration that names one is reported as unreadable rather than silently trimmed to something else.
That is stated in the type's documentation, where an application will look, rather than left as a gap
in the enum.

## 4. The arithmetic

One invariant, shared by measurement, painting and the baseline a control reports:

```
top    = trimming the start ? StartEdgeValue(edge.Start) : Ascent
bottom = trimming the end   ? EndEdgeValue(edge.End)     : Descent + Leading
height = (lineCount - 1) * (LineHeight ?? font.LineHeight) + top + bottom
baseline of the first line = top, measured from the block's top edge
```

with `StartEdgeValue`: `Text` = ascent, `Cap` = cap height, `Ex` = x-height; `EndEdgeValue`:
`Text` = descent, `Alphabetic` = 0.

**The default is the old box, by construction.** `normal` gives `(n-1) * lineHeight + ascent +
descent + leading`, which is `n * lineHeight` - exactly what `TextRenderer.Measure` returned before.
The two expressions are the same arithmetic but not always the same bits, so the untrimmed case with
the font's own line height takes the old expression outright rather than trusting the algebra; the
tests compare it bit for bit, for every font shape the suite can reach.

`LineHeight` has exactly one meaning: **distance between baselines, never the outer edges**. Trimmed,
the outer edges come from the spec; untrimmed, from the font's ascent, descent and leading.

Worked example, the embedded test face at 16 px - the same shape as Segoe UI's numbers in section 1:
ascent 16.4, descent 4.4, leading 0, cap 11.168, x-height 8.256. One line measures 20.8 as `normal`,
**11.168** as `cap alphabetic` and **8.256** as `ex alphabetic`. Three lines measure 62.4 as `normal`
and `2 * 20.8 + 11.168 = 52.768` trimmed, a saving of exactly the ascender room the first line gives
up: the interior spacing does not move.

### 4.1 The one deliberate difference from CSS

CSS splits `line-height` into half-leading above and below the text. This does not: the leading stays
entirely below the baseline, which is where it was before this feature existed.

The untrimmed box therefore comes out the same total height as CSS's - `ascent + descent + leading`
either way - but the ink sits `leading / 2` **higher** in the box than CSS would put it. Splitting it
would move the ink of every label already on screen, so it is not done. An application that needs
CSS's exact inner placement sets `LineHeight` and trims its start edge.

The defaults match CSS in the way that matters - `normal` is the initial value in both, and in both it
changes nothing - which is what keeps this feature from resizing an existing application.

## 5. Where the code changed

**`TextBoxSpec.cs`** (new, `Core/`) - the value, the grammar and the edge arithmetic. It computes
`StartValue`/`EndValue` from a `RealizedFont` rather than from a font description, so the numbers come
from the same read as everything else.

**`RealizedFont`** - keeps `Ascent`, `Descent`, `Leading`, `CapHeight` and `XHeight` beside
`BaselineOffset` and `LineHeight`. The cap and x-height **fallback chain**, previously inline in
`RichLabel.DrawDecorations`, now lives here and both callers use it: fonts frequently report a cap
height of zero, and a trim to zero would collapse the box. `CapHeight` falls back to `-Ascent * 0.7`
and `XHeight` to `CapHeight * 0.7`, defined once so a trimmed text box and an underline agree about
where the letters are.

**`TextRenderer`** - `Measure`, `GetBlockTop` and `Draw` take
`(TextBoxSpec textBoxSpec = default, float? lineHeight = null)`, and `GetBlockBaseline` follows. The
defaults are "no trim, the font's own step", which is why every existing caller - `RichLabel`,
`TextBox`, the menus, tooltips, list rows, the date picker - is byte-identical without being
touched. `Measure` and `GetBlockTop` share one
`GetBlockHeight`, and `GetBlockBaseline` adds `GetBlockTopOffset`: one expression per question, so a
measurement and the ink cannot drift.

**`Control`** - the two properties, and four `protected` members the converted controls use instead of
calling the renderer themselves: `MeasureText`, `DrawText`, `GetTextTop`, `GetTextBaseline` and
`TextLineHeight`. That is the structural part of "measure and paint must use the same spec": the
properties are read in one place per operation, so a control cannot measure with one trim and paint
with another by forgetting an argument. A control that does not honour the property keeps calling
`TextRenderer` directly, which is what all of them still do.

The threading was harder than it looks in two places, both in `TextRenderer`:

- **`Draw` and `GetBlockTop` disagreed about what to realize.** `Draw` read `font.LineHeight` and then
  called `GetBlockBaseline`, which read it again through a different path. Both now take the step and
  the spec, and `Draw` realizes once for the step, so the two cannot resolve against different faces
  after a font invalidation.
- **The default had to be bit-identical, not merely equal.** `(n-1) * step + top + bottom` is not
  IEEE-identical to `n * step` for every step and count, so the untrimmed default takes the old
  multiplication. A one-ulp difference would be invisible until a label's height landed exactly on an
  integer and `MathF.Ceiling` moved it.

**`Label`** - `MeasureContent` measures with the pair, `OnPaint` paints with it, `TryGetBaseline`
reports the trimmed top, and both selection methods (`GetSelectionOffset`, `GetSelectionRects`) step
with `TextLineHeight` and start at `GetTextTop`. The selection arithmetic repeats the block-top
calculation - that predates this change - so it has to use the same spec or hit-testing drifts from the
ink, and a click lands on the wrong line of a trimmed wrapped label.

**`Button`, `SplitButton` and `ToggleControl`** - each threads the pair through its measurement, its
painting and its baseline through the four helpers above. `SplitButton` overrides the button's measure
and paint, so it needed the same two call sites replaced; leaving it alone would have left a subclass
whose text is painted untrimmed under a base class that reports a trimmed baseline. A button is where the ascender slack hurts most: a 24 px
button's preferred height drops from 48 to 33 logical pixels with the cap edges, because the box is
`padding + cap` instead of `padding + full line box`.

**`RichLabel`** - untouched apart from using the shared cap/x-height fallbacks.

## 6. Which controls honour it

| control | honours `TextBoxSpec` / `LineHeight` | why |
| --- | --- | --- |
| `Label` | yes | the control the feature was written for |
| `Button` and `SplitButton` / `DropDownButton` | yes | one line, padding top and bottom, so the slack is the most visible. `SplitButton` overrides measure and paint rather than inheriting them, so it was converted too - leaving it out would have given it a base class that reports a trimmed baseline and a subclass that paints an untrimmed one |
| `ToggleControl` (`CheckBox`, `RadioButton`) | yes | same, with the glyph still setting a floor |
| `RichLabel` and `LinkLabel` | **no, not yet** | mixed fonts need a per-run rule (7) |
| `TextBox` | **no** | it is not auto-sized, so trimming would move its ink without changing its box, which is a separate decision |
| menus, tooltips, list rows, headers, the status line | **no** | they draw through `TextRenderer` directly and keep the full line box |

That table is in the XML documentation of `Control.TextBoxSpec` and `Control.LineHeight` as well,
because a property that silently does nothing on half its audience is the wart this section exists
to avoid.

## 7. `RichLabel`, and the rule that is not built

`RichLabel` is out of scope. Its block model is different - the height is the sum of per-line heights
with no single line height to step by - and a mixed-font line resolves `cap` and `ex` per run rather
than per block.

The rule, when it is built: for the first line, the top edge is the **maximum** of the start edge's
value across that line's runs, and for the last line the bottom edge is the maximum of the end edge's
value. Maximum rather than the first run's, because the tallest capitals on the line are the ones that
have to fit. Nothing in this change assumes otherwise; `TextBoxSpec`'s edge methods take a
`RealizedFont` precisely so a per-run caller can pass each run's own.

## 8. The benefit worth naming

With `Cap` as the start edge, a control reports its baseline at cap height rather than at the ascent.
In a `StackPanel` with `AlignBaselines`, that means a 12 px label and a 20 px label line their
capitals up rather than their ascender boxes - which is what baseline alignment exists for, and what
the mechanism could not do while every control's baseline was its ascent. It is the same mechanism
`dev-docs/BASELINE-ALIGNMENT.md` describes, with a different number underneath.

## 9. Tests

`TextBoxSpecTests` - the grammar: every form, order-insensitivity, case-insensitivity, the
`auto`-versus-`normal` distinction, the single-keyword rule, invalid declarations falling back to
`Normal` while `TryParse` says so, null and empty, equality, hashing, `ToString` round-tripping.

`TextBlockTests` - the arithmetic: the default measured, baseline-reported and **painted** byte for
byte against the pre-change expressions (including a bitmap diff, which is what proves the ink did not
move); every trim and edge against the worked numbers; single versus multi-line, proving only the outer
edges move; `LineHeight` replacing the step and not the edges; the label's trimmed measure and reported
baseline; that an equal assignment invalidates nothing and a changed one re-measures; and `Button` and
`ToggleControl` measuring, and reporting their baseline, exactly as before at `Normal` and shorter with
a spec.

The cap/x-height fallback is tested directly rather than through a font. No face on the development
machine reports a cap height of zero - 95 installed families checked - so a test that went looking for
one would exercise the branch only on a machine where it is unreachable. The fallback is therefore two
pure functions, `RealizedFont.CapHeightOf` and `XHeightOf`, that the constructor calls: they take the
reported value and the number to fall back on rather than `SKFontMetrics`, which cannot be built by
hand, and the tests pin the chain with synthesised numbers - a zero and a negative both falling back to
seven tenths, and a reported x-height winning even when the cap height had to be guessed. That is the
cross-platform hazard covered: FreeType, DirectWrite and CoreText do not agree about which faces report
these metrics, and a face loaded from a file may report none of them.

## 10. What is not done

- **Inheritance.** `TextBoxSpec` and `LineHeight` are per-control. The union machinery that makes
  `Font` inherited is deliberately not used.
- **`RichLabel`** (7), **`TextBox`**, and the controls that draw their own text (6).
- **`ideographic` / `ideographic-ink`** (3).
- **A demo page.** The render diff over the sample's pages is the evidence that the default changed
  nothing; a page that shows trimming on purpose is the obvious follow-up and is not in this change.
