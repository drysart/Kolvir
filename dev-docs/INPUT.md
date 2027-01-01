# Input routing

One chain from the root of the tree to the control an event is aimed at, walked twice - a capture
pass, in which a container may take an event before the control sees it, and a bubble pass, in which
the control handles it and each container may watch or stop it - with a key press and release, a
pointer press, release and move, and a wheel turn all routed through it.

Status of this document: **a description of the layer as it is built.** Everything here is in the
tree. The decisions are marked **D***n* and each one carries the reasoning that produced it, because
that reasoning is not history - it is why the design is the shape it is, and it is what stops the same
question being reopened. Where this document and the code disagree, the code is what shipped and this
paragraph is the one that is wrong. Section 8 records which of the claims about the three platforms
have been measured on real hardware and which have not, because a routing layer is easy to design and
hard to prove.

The document covers keyboard and mouse together because they are the same problem - an event with a
target, a path to it, and a decision at each node - and because designing them separately is how a
toolkit ends up with three input mechanisms instead of one.

## 1. The ladder

Six rows, outermost first; the path row is walked twice, so the diagram shows it once per pass:

```
input sinks                newest first: an open menu, a popup, an input blocker
  Host, capture            the input that manages the selection
    Window, capture        Alt+mnemonic, the menu accelerators, focus traversal
      Path, capture        root -> target, inclusive; opt-in; may stop propagation
      Path, bubble         target -> root; the target's own handling is dispatched here
    Window, bubble         window-level defaults for what the tree declined - nothing today
  Host, bubble             the commands that consume the selection
```

Both tiers carry the two pass names because a tier sits on both sides of the path and the pass is
what reaches it: `Host, capture` and `Window, capture` are seen on the way in, `Window, bubble` and
`Host, bubble` on the way out. One vocabulary, used for a position as well as a direction.

| Row | What lives there | Where |
| --- | --- | --- |
| Input sinks | `IInputSink`: open menus, popups, input blockers. A stack rather than a tree; a sink that is also an `IInputPathSink` names a path instead of delivering the key itself | `FindSinkForKeyDown` (`UiHost.cs:2729`), `IInputSink.cs:29`, `IInputPathSink.cs:29` |
| `Host, capture` | the input that **manages** the selection (**D17**). For a key it has nothing to claim and is named rather than called; for a press it is `RunHostCapture` | `UiHost.cs:1651`, called from `UiHost.cs:1595` |
| `Window, capture` | Alt+mnemonic (**D4**), the menu bar's accelerators (**D5**, **D24**), and `Tab` / `Shift+Tab` focus traversal | `RunWindowCapture` (`UiHost.cs:2214`) |
| Path | the control tree, twice - down and then up - with the target's own handling dispatched from its visit to the bubble pass | `Route` (`UiHost.cs:2453`), `RouteCapture` (`:2541`), `RouteBubble` (`:2571`) |
| `Window, bubble` | nothing: a window-level default for what the tree declined has no occupant | - |
| `Host, bubble` | the commands that **consume** the selection - Copy and Copy as plain text - and, for a context menu, the application-wide handlers (**D6**, **D18**) | `RunHostBubble(KeyEventArgs)` (`UiHost.cs:2258`), `RunHostBubble(ContextMenuEventArgs)` (`:2011`) |

A popup's tree is a second path rather than a second ladder: it hangs **inside the host tiers and
ahead of the window tiers**, so the owner's `Host, capture` and `Host, bubble` wrap it and its own host
supplies the two positions just inside them. D25, at the end of 3.4, is the whole of that.

"Capture" is also `CaptureMouse`, and this document spells that one **pointer** capture everywhere it
could be confused - the pointer's capture overrides the target, not the phase. The DOM has the same
overlap between its capture phase and `setPointerCapture`, so this is a known collision rather than a
second mechanism.

### 1.1 A key press, end to end

`UiHost.ProcessKeyDown` (`UiHost.cs:2083`) takes `(key, modifiers, isRepeat)` from the backend and
runs the rows in order.

**The sinks.** `FindSinkForKeyDown` (`UiHost.cs:2729`) walks the stack newest-first and offers the
press to each sink's `ProcessKeyDown(key, modifiers, isRepeat)` (`IInputSink.cs:43`). The sink that
answers true has the key, and it is remembered in `_keysTakenBySinks` (`UiHost.cs:49`) because the
release belongs to the sink too. There are three implementations: `Overlay` (an input blocker,
`Overlay.cs:32`), `MenuView` (`MenuView.cs:493`) and `PopupInputSink` (`PopupInputSink.cs:99`).

**A sink that names a path does not deliver.** `MenuView` and `PopupInputSink` implement
`IInputPathSink`, so what they answer is *whose* key it is: `NamesPath`, `PathHost` and `PathTarget`
(`IInputPathSink.cs:40-52`). `RouteSinkKeyDown` (`UiHost.cs:2130`) then walks the popup's or the
menu's own path between the owner's two host tiers and offers whatever it declined to the window's
tiers. A sink that decides the key on policy instead - Escape belongs to a popup whether it closes on
it or not, Tab cycles a popup's own tree - answers with `NamesPath` false and nothing is delivered.
D25 is the whole of the popup's ladder.

**The window tier.** `RunWindowCapture` (`UiHost.cs:2214`) asks the menu bar for an Alt+mnemonic
(`MenuBarView.ProcessKeyDown`, `MenuBarView.cs:95`), then `Window.TryInvokeShortcut` (`Window.cs:581`)
-> `MenuBar.TryInvokeShortcut` (`MenuBar.cs:66`), which searches submenus and skips a disabled item's
shortcut so the key carries on down the chain (**D24**, `MenuBar.cs:90-95`), then moves the focus on
`Tab`. Each one claims the key by stopping propagation, so neither the path nor the selection sees it.

**The path.** The target is the focused control (`RouteWindowKeyDown`, `UiHost.cs:2176`) and `Route`
(`UiHost.cs:2453`) walks its ancestors from a buffer the host keeps: `RouteCapture` (`:2541`) offers
the event to each node root-first through `Control.OnInputCapture` (`Control.cs:4239`), and
`RouteBubble` (`:2571`) offers it to the target and then each ancestor through
`Control.OnInputBubble` (`Control.cs:4269`), which dispatches `OnKeyDown` at the target.
`IsCapturing` is true during the first walk and false during the second. A node that stops propagation
ends its walk - and stopped in the capture pass, the bubble pass never runs, so the target's own
handling does not happen either.

**The host tier's bubble side.** `RunHostBubble` (`UiHost.cs:2258`) is reached only when the whole path
declined the key and a selection exists. The shortcuts are matched as `Shortcut`s
(`CopySelectionShortcut`, `UiHost.cs:2912`) rather than compared against `Modifiers.Control`, so
Ctrl+Shift+C is not taken by the Ctrl+C path and macOS reaches both through Cmd.

A key the tree claimed produces no text and ends the composition that was following it. On Windows
that is inherited rather than added: returning true from `ProcessKeyDown` keeps `TranslateMessage` from
making a `WM_CHAR` (`Win32ApplicationBackend.cs:588-614`), and `TryHandleKeyDown` cancels a live
composition when the UI took the key (`Win32WindowBackend.cs:1441-1451`). AppKit and GTK4 keep the
claimed key from the input method instead of taking it from it (`AppKitSkiaView.cs:991-1002`,
`Gtk4SkiaView.cs:1263-1270`). That rule is **D21** in 3.3, and section 8 says which of the three
halves has been measured.

**A release** is routed by `ProcessKeyUp` (`UiHost.cs:2307`): the sinks first, in the same order, then
the focused control's path - whatever has the focus *now*. Section 2.2 is why.

### 1.2 A pointer press, end to end

`UiHost.ProcessMouseDown` (`UiHost.cs:1560`) is the pointer's entry point and runs the same rows in
the same order.

**A popup's press reaches the owner's tiers first.** When this host belongs to a popup (`_windowHost`),
`RunHostCaptureForPopupPress` (`UiHost.cs:1735`) runs the owner's `Host, capture` before anything in
the popup. What it says on such a press is that the press is not the owner's to manage: no owner
selection begins, extends or clears, because a press that picks a command *for* the selection cannot
also mean there is none (4.3). What it does own there is the modal hold - a layer of the owner's tree
that covers the point holds the press before it enters the popup.

**The host tier's capture side.** `RunHostCapture` (`UiHost.cs:1651`) decides whether the press begins,
extends or clears the selection, and decides it before the control under the pointer is told about the
press (**D17**).

**The path.** The target is the hit control, which the press also stores as `_captured`
(`UiHost.cs:1585`), and the event travels the same two passes with `Kind = PointerPress`. The pointer
side of the ladder has no window tier, and that is a decision rather than a gap - **D19**, below.

**The host tier's bubble side.** `RunHostBubbleForPopupPress` (`UiHost.cs:1763`) closes a popup's press
with the owner's bubble tier, which holds the commands that consume the selection - and a press is not
one of them.

Releases, moves and wheel turns are the same shape with a different target and a different
`InputEventKind` (`EventArgs.cs:104`). Section 2 is the whole of what differs.

**D19. Pointer events use the same ladder as keys, and both window-tier pointer positions are empty.**
The ordering is uniform because a ladder with two exceptions in it is not a model, it is three
mechanisms with a diagram; the cost of uniformity is one empty loop over the path when no control on
it overrides the pass, which is the cost the same pass has for keys.

No control in the tree overrides the pointer side of it, and no modal needs one to: a modal blocks
presses with an `IInputSink` above the ladder (`Overlay.cs:32`), not by intercepting them in it. The
pass is there because it is the first place a container's "I want to see this press before my child"
would go - and because leaving it out would mean a control that wanted it had to invent a mechanism of
its own, which is how a toolkit ends up with three.

The window's pointer sides are empty for a reason worth writing down rather than leaving as a gap in a
table. The one candidate - the platform's own non-client handling - is not on the ladder at all. A
borderless window's resize band is answered in `WM_NCHITTEST` and never reaches a control
(`Win32WindowBackend.cs:1985`, `:2738`), and the caption drag is a control's press that hands the
gesture to the system move loop (`Window.TryBeginDrag`, `Window.cs:553`, `Win32WindowBackend.cs:1299`),
which is exactly why `ProcessCaptureLost` is a recovery path rather than a tier (4.1). So
`Window, capture` is not where that work belongs, and treating it as that would send a reader to
implement something the platform already owns. What would legitimately occupy it is a window-level
gesture the UI itself owned - a resize grip or an in-client move handle driven by the toolkit rather
than by the platform - and nothing does. `Window, bubble` has no candidate at all: a window-level
default for an unclaimed press would be a second, competing hit test, which is the thing the path
exists to avoid. Both positions stay in the ladder so that the ordering is one rule; neither has an
occupant, and both say so here rather than in the next reader's question.

## 2. The target, and the streams beside the path

### 2.1 Choosing the target

Everything outside the target travels the same ladder in the same order, so a reader who can predict a
key press can predict a pointer press by changing one line:

| Event | Target |
| --- | --- |
| Key press | the focused control (`UiHost.cs:2176`) |
| Key release | the control that has the focus **now** (`UiHost.cs:2307`, `:2378`) |
| Pointer move | `_captured ?? HitTest(location)` (`UiHost.cs:1498`) |
| Pointer press | the hit control, stored as `_captured` (`UiHost.cs:1585`) |
| Pointer release | `_captured ?? HitTest(location)`, then cleared (`UiHost.cs:1690-1691`) |
| Wheel | `_captured ?? HitTest(location)` (`UiHost.cs:1926`) |
| A popup's key | the sink's `PathTarget`, walked as the popup's own path (`UiHost.cs:2130`) |
| Context menu | the hit control (`UiHost.cs:1974`) |

`HitTest` (`UiHost.cs:2981`) asks the overlays first, newest first, then the menu bar, then the root -
so an open menu's dismiss catcher takes the press it exists to take, and a title of the bar's own open
menu still switches or closes it under the catcher (`UiHost.cs:3010-3020`).

### 2.2 The release

The layer keeps no memory of the path a press travelled. A key release is aimed at the control that
has the focus now, whatever had it when the key went down; a pointer release follows the pointer
capture, which the host set on the press. The asymmetry is deliberate and it is **D23** in 3.1. Its
cost is keyboard-only: a `Button` activated by Space or Enter that loses the focus between the press
and the release never sees the release, which is what a browser does too. A pointer release is never
affected by the focus - the target is the hit test, or the capture that overrides it - which is what
makes drag-off-then-release cancel the click instead of stranding the button pressed.

The one piece of memory that does survive is the sinks': `_keysTakenBySinks` (`UiHost.cs:49`) answers
"which sink took this key", not "which controls saw it". That is why Escape, whose press closed a
popup, does not reach the control behind it on the way up (`UiHost.cs:2307-2330`).

### 2.3 Text, and the composition around it

**D15. Text input is not routed.** `ProcessTextInput` (`UiHost.cs:2592`) keeps its own route - the
sinks, then the focused control - and the path does not carry characters (`IInputSink.cs:63`,
`ProcessTextInSinks` at `UiHost.cs:2787`). Character entry is a different stream: composition, dead
keys, multi-character commits, and routing it "the same way" would mean deciding what a container can
do with a committed syllable, which has no good answer. What the layer does own is the boundary: a key
claimed on the path stops the text and the composition that would have followed it, on every backend
(**D21** in 3.3). Text a popup receives goes into the popup's tree or nowhere
(`PopupInputSink.cs:193-208`), for the same reason - the control behind the popup must not receive
what the user typed at it.

### 2.4 Repeats

A held key arrives as a stream of presses, and every one is routed exactly like a fresh press, through
the sinks and through both passes. `KeyEventArgs.IsRepeat` (`EventArgs.cs:292`) says which of them are
the platform repeating, so the decision - whether a repeat is another action - sits with the control or
the handler rather than with the router. **D22** in 3.3 is the whole of it, including where each
backend gets the flag and which one synthesises it.

### 2.5 The three streams beside the path

Three things that look as though they belong on the ladder, recorded here so a reader does not go
looking for them there:

- **Hover.** Enter and leave are state, not routed events. `SetHovered` (`UiHost.cs:1848`) builds the
  chain from `Control.HoverIncludesChildren` (`Control.cs:1848`) and raises leave deepest-first and
  enter shallowest-first. It uses the same path buffer the route does - `RentInputPath` at
  `UiHost.cs:1862` is the only caller besides `Route` - which is how the tree has one definition of
  the ancestors above a control. **D10** and **D11** in 4.2.
- **The context menu.** `ProcessContextMenu` (`UiHost.cs:1972`) asks the hit control, which walks to
  its nearest ancestor with a handler (`Control.RaiseContextMenuOpening`, `Control.cs:662`) and builds
  the menu from its own or the nearest ancestor's `ContextMenu` (`Control.cs:686`); when that yields
  nothing, the host tier's bubble side runs the application-wide handlers and then the selection's
  Copy (`UiHost.cs:2011`). It has the two tiers and not the path, and it is entered from the
  platform's own message rather than from a routed press. 4.3 is why it is still the proof.
- **Drag and drop.** `DragDropRouter` walks upward from the hit control until a container accepts the
  payload, treating `DragDropEffects.None` as "declined, ask my parent" (`DragDropRouter.cs:149`),
  with a `HitTest` of its own (`:231`). That is a bubble pass with an accept predicate, written for the
  feature's own router rather than for the host's pointer entry points, so it borrows the shape
  without the tiers. 4.4.

## 3. The model

Sections 1 and 2 describe what the code does. This is the design behind it, and the decisions that
keep it that way.

### 3.1 One path, two passes

Every routed event is aimed at one **target**, and the **path** is that target and its ancestors, root
first. Outside the path sit the tiers that are not controls - the sink stack, the host's and the
window's - and each of them appears on both sides of it. The DOM's `document` has exactly that shape:
capture listeners on it run before any element, bubble listeners run after all of them.

- The **capture pass** walks root -> the target, inclusive. A node that calls `StopPropagation()` ends
  the dispatch: the rest of the path is not asked and the target's own handling does not run. This is
  where Alt+F beats a text box, and where a modal dialog keeps keys from escaping.
- The **bubble pass** walks target -> root, and the target's own handling happens inside it. At the
  target the node raises its bubble handlers and then dispatches the legacy virtual - `OnKeyDown` for a
  press, `OnKeyUp` for a release, and the matching pointer virtual for a pointer press, release, move
  or wheel turn - which is what the default body of `OnInputBubble` is for (3.3). The same call stops
  the rest of the bubble. This is where a panel watches Ctrl+S, and where a split container notices a
  key its divider child did not want. The wheel is the one event whose own handling is dispatched at
  every node on the pass rather than at the target, because the containers above the pointer are what
  act on a turn; D13 carries that carve-out and the reason it exists.
- **An inert control is a wall across both passes.** The capture walk stops *before* the first node
  whose `EffectiveInert` is true - that node's capture handlers do not run, and neither do the handlers
  of anything between it and the target - and the bubble walk then starts at the node before it, so if
  the first inert node is at index `d` the capture pass covers `0..d-1` and the bubble pass `d-1..0`.
  `EffectiveInert` is true for a control that is inert and for one that is disabled, and it is
  inherited, so a disabled or inert container takes its whole subtree off the route as a subtree. The
  event is confined to the contiguous reachable prefix of the path, and `InputEventArgs.Target` is left
  pointing where it always did, which means the legacy virtual is never dispatched for an event whose
  target was skipped. The capture pass returns where it stopped, and the bubble pass uses that as its
  bound: one scan, one buffer (**D26**).
- **Two passes, not three.** The target is a node of both, which is the DOM's own shape: a listener on
  the target runs in the capture phase and again in the bubble phase. What the DOM calls the default
  action is, here, the legacy virtual that `OnInputBubble`'s default body dispatches at the target, so
  there is still no third stage. `InputEventArgs.IsCapturing` is what tells a node which visit it is
  in, and it is the property that keeps the two visits from being confusing.
- **The target's own handling is skipped** when propagation was stopped in the capture pass, or when
  the default was prevented. The first is reachable from the target itself: a control that calls
  `StopPropagation()` in its own `OnInputCapture` never reaches its `OnKeyDown`
  (`InputRoutingTests.TheTargetCanStopItsOwnCaptureVisitAndNeverReachItsKeyDown`). That is a state
  worth naming rather than a hazard - it is how a focused control says "nothing in here acts on this
  key" - and it is why stopping propagation at the target is not softened into the bubble.

**D23. The release follows the DOM: focus for keys, pointer capture for pointers.** The DOM keeps no
memory of the path a press travelled. `keyup` is dispatched to the element that has the focus *now*,
whatever was focused when the key went down, and `pointerup` goes to the element holding pointer
capture. Kolvir follows both:

- a key release is aimed at the currently focused control, which is what `ProcessKeyUp` does
  (`UiHost.cs:2307`);
- a pointer release is aimed at `_captured ?? HitTest(location)` (4.1), and the host sets capture on
  every press (`UiHost.cs:1585`), so in practice at the control the press landed on. The focus plays
  no part in it: the target is the hit test, or the capture that overrides the hit test.

The alternative - remembering the path a press travelled, the way `_keysTakenBySinks` remembers which
sink took which key - is **not** adopted, because it is not what a browser does. It would also carry a
question of its own, what a remembered path means for a node that has since been removed, disabled or
hidden; not remembering removes the question.

The consequence is worth stating plainly, because it will look like a defect the first time someone
meets it - and because it applies to **keys only**:

- **Keys**: a `Button` activated by Space or Enter that loses the focus between the press and the
  release never receives the release, so it never gets its click. A browser behaves the same way,
  because `keyup` follows the focus there too.
- **Pointers**: there is no such cost, and the focus must not be allowed to create one. A `Button` that
  received its `mousedown` receives its `mouseup` whatever the focus does, because the target is the
  hit test or the pointer capture the host set on that press. That is what makes drag-off-then-release
  behave: the button still sees the release, and cancels the click because the pointer left it.

The asymmetry is the DOM's, and it is correct rather than a rough edge to smooth out - writing the
pointer rule in terms of focus would break the drag case above. Both rules are in the developer guide
next to the repeat rule in D22. The sink memory stays as it is: a sink sits above the tree rather than
on the path, and `_keysTakenBySinks` answers "which popup took this key", not "which controls saw it".

What each tier claims is section 3.4. The path is the same machinery for keyboard and mouse; only the
*target* differs, and section 4 is the whole of that difference.

### 3.2 Two axes, four combinations

`Handled` and `DefaultPrevented`, independent of each other:

| `Handled` | `DefaultPrevented` | The node is saying |
| --- | --- | --- |
| clear | clear | "not mine, carry on" - the observer case |
| clear | set | "not mine, but nothing should act on it" - the modal or read-only case |
| set | clear | "I have it; stop asking; the target may still do its own thing" |
| set | set | "I have it, and that is the end of it" |

Two flags, four combinations, and all four are useful - which is the argument against the enumeration
this started as. `StopPropagation()` sets the first, `PreventDefault()` sets the second, and a node
that wants both calls both. There is no combined verb, because "stop the walk" and "skip the default"
are separate decisions and a name that bundles them hides which one the caller meant.

**D1. Two flags, not one "handled" boolean.** One flag cannot express "I want this key but there is
nothing to act on right now", which is the read-only field's Backspace and the modal overlay's
everything. It also cannot express "I acted, and the control below me may still act", which is the
difference between watching Ctrl+C and taking it. The two questions were already separate in the
code's own vocabulary - `KeyEventArgs.Handled` is consulted twice, once by the control
(`TextBox.cs:997`) and once by the router (`UiHost.cs:2194`) - and collapsing them is what makes every
observer a swallower.

**D2. `Handled` keeps its name - the one place this is not the DOM's - and its old meaning at the
target implies the second.** The DOM spells the two as `stopPropagation()` and `defaultPrevented`, a
method and a property, and has no readable property for "propagation was stopped": `cancelBubble` is a
legacy, half-write-only leftover. `Handled` fills that role here, every control's key override already
reads it, and keeping it is a decision rather than an oversight. The implication is permanent rather
than a step on the way somewhere: an installed application handler that sets `Handled` expects the
control's built-in path to be skipped, and a release that quietly stopped skipping it would make text
boxes insert characters the application had filtered out. The default body of `OnInputBubble` is where
that implication is written (`Control.cs:4283-4293`): at the target, `Handled` sets
`DefaultPrevented` before the dispatch decision is made.

The rest of the vocabulary is the DOM's, deliberately, because a reader who knows `addEventListener`
should not have to learn a second set of words for the same two phases:

| DOM | Kolvir | Means here |
| --- | --- | --- |
| `addEventListener(type, fn, true)` | `OnInputCapture` / `AddInputCaptureHandler` | the capture pass, root first |
| `addEventListener(type, fn)` | `OnInputBubble` / `AddInputBubbleHandler` | the bubble pass, target first |
| `stopPropagation()` | `StopPropagation()` | no further node is asked |
| `defaultPrevented` | `DefaultPrevented` | the target's own handling is skipped |
| `preventDefault()` | `PreventDefault()` | sets `DefaultPrevented` |
| `cancel` / rollback | *nothing* | nothing is undone; a handler stops what has not happened yet and never undoes what has. The word "cancel" is not used for either flag, because there is nothing to roll back |

### 3.3 The two axes, in code

The shape, with the bodies shortened and the comments that explain them kept:

```csharp
namespace Kolvir;

/// <summary>One routed input event: a key, or a pointer press, release, move or wheel turn.</summary>
public class InputEventArgs
{
    /// <summary>The control the event was aimed at. The default bubble body dispatches the legacy
    /// virtual only on this node, which is what makes the target's own handling happen inside the
    /// bubble pass rather than in a phase of its own.</summary>
    public Control? Target { get; internal set; }

    /// <summary>True during the capture pass, false during the bubble pass - so a node that is the
    /// target can tell its two visits apart.</summary>
    public bool IsCapturing { get; internal set; }

    /// <summary>No further node is asked. At the target it also skips the control's own handling.</summary>
    public bool Handled { get; set; }

    /// <summary>The target's own handling is skipped; the walk carries on.</summary>
    public bool DefaultPrevented { get; set; }

    public void StopPropagation() => Handled = true;
    public void PreventDefault() => DefaultPrevented = true;

    /// <summary>Which input event this is, so the default bubble body knows which legacy virtual to
    /// dispatch at the target.</summary>
    internal InputEventKind Kind { get; set; }

    /// <summary>The event as it should be offered to one node: this instance, or a copy of a pointer
    /// event whose location is in that node's own coordinates.</summary>
    internal virtual InputEventArgs ForControl(Control control) => this;

    /// <summary>Carries the flags a node set on its localized copy back to the event being
    /// routed.</summary>
    internal void CopyFlagsFrom(InputEventArgs e) { /* Handled, DefaultPrevented */ }
}

internal enum InputEventKind
{
    None = 0,       // a kind the bubble body does not dispatch
    KeyPress,
    KeyRelease,
    PointerPress,
    PointerRelease,
    PointerMove,
    PointerWheel,
}

public class Control
{
    private Action<object, InputEventArgs>? _inputCapture;
    private Action<object, InputEventArgs>? _inputBubble;

    /// <summary>Capture pass: root to the target, inclusive. The default raises the handlers and
    /// claims nothing.</summary>
    protected virtual void OnInputCapture(InputEventArgs e) => _inputCapture?.Invoke(this, e);

    /// <summary>Bubble pass: target to root. The default raises the handlers and, at the target,
    /// dispatches the legacy virtual after them.</summary>
    protected virtual void OnInputBubble(InputEventArgs e)
    {
        _inputBubble?.Invoke(this, e);

        // The wheel is the one kind offered to every node on the pass; every other kind only at the
        // target (**D13**).
        if (!ReferenceEquals(e.Target, this) && e.Kind != InputEventKind.PointerWheel) return;

        // A handler that set Handled at the target means "skip the control's own handling" (**D2**).
        if (e.Handled) e.PreventDefault();
        if (e.DefaultPrevented) return;

        switch (e.Kind)
        {
            case InputEventKind.KeyPress when e is KeyEventArgs key: RaiseKeyDown(key); break;
            case InputEventKind.KeyRelease when e is KeyEventArgs key: RaiseKeyUp(key); break;
            case InputEventKind.PointerPress when e is MouseEventArgs p: RaiseMouseDown(p); break;
            case InputEventKind.PointerRelease when e is MouseEventArgs p: RaiseMouseUp(p); break;
            case InputEventKind.PointerMove when e is MouseEventArgs p: RaiseMouseMove(p); break;
            case InputEventKind.PointerWheel when e is MouseEventArgs p: RaiseMouseWheel(p); break;
        }
    }

    public IDisposable AddInputCaptureHandler(Action<object, InputEventArgs> handler);
    public void RemoveInputCaptureHandler(Action<object, InputEventArgs> handler);
    public IDisposable AddInputBubbleHandler(Action<object, InputEventArgs> handler);
    public void RemoveInputBubbleHandler(Action<object, InputEventArgs> handler);
}
```

`Target`, `IsCapturing` and `Kind` are `internal set` rather than public setters: the router is what
stamps them, and an internal setter keeps all three read-only outside the assembly, so no public
constructor parameter or setter had to appear for the router's sake. `Kind` exists because the args
otherwise carry nothing that tells a press from a release - both are a `KeyEventArgs` - and the default
body has to choose between `RaiseKeyDown` and `RaiseKeyUp`. `None` is the zero value, so args nobody
stamped dispatch nothing rather than silently reading as a press.

`KeyEventArgs` and `MouseEventArgs` derive from `InputEventArgs` and keep their own payload: `Key`,
`Modifiers`, `Location`, `Button`, `Buttons`, `ClickCount`, `Delta`, and the host-relative
`HostLocation`. Their `Handled` is the inherited one - the same property, with one meaning instead
of two. `KeyEventArgs` also carries `IsRepeat` (D22), and `MouseEventArgs` overrides `ForControl` to
re-express `Location` in the receiving control's coordinates (`EventArgs.cs:211`), which is what
lets a handler test the position against `Bounds` without converting anything. `Button` names the
button a press, release or click is about; `Buttons` is the set of buttons held at the time, which
is how a move reports a drag in progress. The same `MouseEventArgs` is delivered to the click,
double-click and hover enter/leave handlers, with the pointer localized to that control and the
click's button and modifiers carried over from the release that completed it. A keyboard activation
supplies event data with no pointer location or button (`Target` is the control, `Location` is
empty, and `Button`/`Buttons` are `MouseButtons.None`).

Five rules are readable from that body, and each of them is why the dispatch belongs there.

**The body dispatches with `Raise*`, not with `On*`, because `Raise*` is the entry point that applies
the `EffectiveInert` gate.** Every member of that family has the same shape - `RaiseKeyDown`
(`Control.cs:4132`), `RaiseKeyUp` (`:4141`), `RaiseMouseDown` (`:4057`), `RaiseMouseUp` (`:4065`),
`RaiseMouseMove` (`:4073`), `RaiseMouseWheel` (`:4082`) - and each one runs its `On*` only while the
control is reachable. A default body that called `OnKeyDown` directly would let an inert control act on
input, which is a behavioural difference and not a naming preference. The rule that
follows is worth stating once, because it is the kind of thing an implementer gets wrong once:
**`Raise*` dispatches and `On*` is overridden.** The default bubble body is a dispatcher, so it
belongs on the `Raise*` side, and a control that overrides `OnInputBubble` and wants its own handling
reached should reach it the same way. The route is what keeps an inert subtree off an event in the
first place (3.1, **D26**); the gate inside `Raise*` is the second line, for a dispatcher called
directly and for a node a handler made inert earlier in the same walk (`Control.cs:4160-4173`, and
`InputRoutingTests.ADisabledControlRaisesItsHandlersAndDoesNotActOnTheKey`).

**The args are the channel, and the whole family returns `void`.** The outcome rides on the args: the
default bubble body reads `Handled` and `DefaultPrevented` off them, and a `bool` beside them would be
a second channel that could only disagree with the first. Returning `void` from every member costs
nothing, because the family is `internal` and non-virtual - a return type is not public surface, and no
override anywhere names it - and the call sites that want the outcome read `e.Handled` off the args
instead: `UiHost.ProcessMouseWheel` (`UiHost.cs:1942`), the focused control's press (`:2194`),
`MenuView.ProcessKeyDown`, and the popup's sink, whose claims are the `IInputPathSink` answer rather
than a `bool` beside it.

**The order inside the node is the order `KeyEventArgs.Handled` documents.** A control runs its
handlers first and skips its own handling when the flag is set (`TextBox.cs:997`), so the bubble
handlers on the target run before its built-in handling and can suppress it - one body, one order, and
not a new one arrived at by accident.

**Only the target dispatches the legacy virtual, and that is structural.** The `e.Target != this` test
is the whole of D13: an ancestor is on the bubble pass, runs its handlers, and returns, so `OnKeyDown`
cannot fire anywhere but at the node the event was aimed at. No rule has to be remembered and none can
be broken by a later edit to the walk. The wheel is the single exception, and it is a carve-out on that
test rather than an opening in it: `e.Kind != InputEventKind.PointerWheel` lets the wheel dispatch its
own handling on an ancestor's visit too, because a turn is what a container acts on for the control it
holds. D13 states why that shape is preserved, and the body in `Control.cs:4278-4281` names the gate.

**An override that does not call `base.OnInputBubble(e)` suppresses the control's own handling.** This
is the house convention rather than an exception - the virtual is the raiser, `OnClick`'s shape
(`Control.cs:4218`), and an override that skips `base` hides the subscribers - but it is the one sharp
edge the shape introduces: a control that overrides `OnInputBubble` and forgets the call stops
receiving `OnKeyDown` whenever it is the target
(`InputRoutingTests.AControlThatOverridesOnInputBubbleWithoutCallingBaseLosesItsOwnHandling`). It is
in the developer guide beside the existing rule about handlers and overrides.

**The virtual is the raiser, and the two participation routes compose rather than compete.** The
default body of each virtual raises the handlers added with its `Add...Handler` pair, so
`base.OnInputCapture(e)` forwards to subscribers and an override that never calls it suppresses them
for that control. A `TabControl` that overrides `OnInputBubble` to mirror its selection and an
application that subscribes a handler to the same control both run, the override deciding whether the
subscribers run inside it. Neither can silently displace the other, and neither has to discover the
other's existence to avoid fighting over the event.

**D21. A key claimed on the path stops the text and the composition that would have followed it, and
`Handled` is the flag that stops them.** Returning true from `ProcessKeyDown` prevents `WM_CHAR`
(`Win32ApplicationBackend.cs:588-614`) and cancels a live IME composition
(`Win32WindowBackend.cs:1441-1451`), so the path inherits a meaning on Windows instead of adding one.
No third state is needed: a handler that only watches leaves `Handled` clear, and one that skips the
target's own handling without claiming the key calls `PreventDefault()`. The rule is therefore that
**the characters and the composition follow `Handled`, not `DefaultPrevented`** - a key the tree
claimed produces no text, and a key the tree declined to act on but did not claim still produces its
text.

The same rule is built on the other two backends, neither of which has a `WM_CHAR` to suppress:
AppKit returns from `KeyDown` before `interpretKeyEvents:` and resets its mark when the host took the
key (`AppKitSkiaView.cs:991-1002`), and GTK4 returns from `key-pressed` before the IM context filters
the key and resets its context (`Gtk4SkiaView.cs:1263-1270`). That satisfies the rule in code; what a
real input method with a candidate window open does when its key is taken is a measurement, and
section 8 records that one of the two has now been measured and the other has not.

**D22. Repeats travel the chain, and `KeyEventArgs` grows `IsRepeat`.** Windows sends a repeated
`WM_KEYDOWN` for a held key and the router delivers every one identically, so a held key arrives as a
stream and the router cannot tell a repeat from a fresh press - which would leave every capture handler
to dedupe by hand. Adding the flag does not change the stream; it moves the *decision* to the control,
where it belongs: a control that acts on press decides whether a repeat is another press, and `Button`
- which presses on key-down and clicks on key-up, so a repeat is a press with no click - can say so on
purpose instead of relying on that being right by accident.

Where the flag comes from is per platform, and none of it is derived in the routing layer:

- **Windows**: bit 30 of the `WM_KEYDOWN`/`WM_SYSKEYDOWN` `lParam`, the previous-key-state bit.
  `IsKeyHandledByUi` takes `in NativeMethods.MSG` (`Win32ApplicationBackend.cs:597`) and reads it with
  `IsRepeatKeyDown(message.lParam)` (`:614`, `:622`), then passes it to `TryHandleKeyDown`
  (`Win32WindowBackend.cs:1441`), which is the only path a physical Windows key press takes to the
  host (`:1445`).
- **AppKit**: `NSEvent.IsARepeat` on the event being handled (`AppKitSkiaView.cs:946`). The command
  forwarding below reuses the same event, so `DoCommandBySelector` reads it from
  `_eventBeingInterpreted` (`:1294`) rather than from a flag of its own.
- **GTK4**: the `GtkEventControllerKey` key-pressed signal carries keyval, keycode and state, and none
  of the three says whether the press came from the user or from the toolkit's own auto-repeat. There
  is nothing to read, so the flag is **synthesised** by `Gtk4KeyRepeat`: a press whose keyval, keycode
  and modifier state match the key currently held - tracked from `key-pressed` and cleared by
  `key-released` - is the repeat, and every press of that key up to its release after the first answers
  true (`Gtk4KeyRepeat.cs:3-22`). It is one tracker per view and one per popover, because the two GTK4
  key surfaces have separate key controllers and never share a stream (`Gtk4SkiaView.cs:1261`,
  `Gtk4PopupWindow.cs:369`).

The flag travels on `ProcessKeyDown`, so it is not a Win32 concern even though Windows is where it is
easiest to source. Only the AppKit accelerator feed is synthesized and cannot be a repeat
(`AppKitApplicationBackend.cs:603-606`); the physical presses can.

**Fundamental text-entry behaviour follows the platform, and a text box does not impose uniformity
where the platform has its own answer.** Repeat is the instance that produced the rule. On GTK4 the
toolkit may never be handed a repeat at all, so `Gtk4KeyRepeat`'s answer - possibly `false` for every
press - is what a GTK4 text box should get, because it is what the platform's own text box does.
Holding a key is a fundamental of typing rather than a feature with a portable meaning, and forcing
one answer across three backends would make Kolvir's fields behave unlike the fields around them. The
consequences are narrow and worth naming: a handler that wants repeats on GTK4 may never see one, and
a control that uses `IsRepeat` to coalesce a held key must not assume it ever arrives - the flag is an
answer the control is offered, not one it can require. Section 8 records what has been measured on
each host, and which remaining gap is an accepted platform difference rather than a gap.

**Where the property lives.** On `KeyEventArgs` (`EventArgs.cs:292`), the class that already carries
`Key`, `Modifiers` and `Handled`. It is an optional third constructor parameter defaulting to `false`
(`EventArgs.cs:269`), and both release sites keep their one-line construction, because a key-up has no
repeat. The host's parameter is what carries the value to the property.

**The sinks see it too, or the first tier would be the one that cannot.** `ProcessKeyDown` asks the
sinks before anything else, and a sink never sees a `KeyEventArgs` - it gets raw key and modifiers, and
now the repeat flag beside them (`IInputSink.cs:43`). Sinks already receive repeats, because every
repeated `WM_KEYDOWN` is dispatched identically, so leaving the flag out would not keep repeats away
from them; it would only stop them from telling, which would make "repeats travel the chain" false for
exactly the branch that runs first. The case that makes this concrete is **holding Escape while a menu
is open**: the sink takes the press and closes the menu, the sink is gone by the time the key repeats,
and the repeats land on whatever is behind it. A receiver that can see `IsRepeat` on a key whose press
it never saw can ignore the stream; without the flag it walks Escape or Backspace through a control
nobody pressed it in. So the parameter is on the interface and its three implementations, and on
`MenuBarView.ProcessKeyDown` (`MenuBarView.cs:95`) as well - not a sink, but the other receiver on the
pre-tree path.

Two smaller consequences follow. The synthesized presses pass `false`: `ColorPicker.cs:1384` and
`:1508` re-enter the host with `Host?.ProcessKeyDown(Key.Tab, Modifiers.None)`, and nothing synthesizes
a repeat. And `MenuView` is the opposite case - it raises the key from a press the sink was handed - so
it hands the flag on rather than dropping it.

The consequence for the model is small: repeats are ordinary routed events in both passes, so a
handler that ignores them and one that acts on them are both single expressions. Section 8 records what
has been measured about the flag on the three platforms, and why the GTK4 answer is accepted rather
than pursued (3.3).

**D3. (Superseded by D20.) Participation is an interface, not a virtual on `Control`.** Two reasons,
and the second is the one that mattered. The first is that the capture pass is rare by design (D4), so
the code is retained only by the types that implement it, which is what
[FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) section 5.5 asks for ("use an interface the control
implements, never a virtual on the base class"). The second is the hazard: a new virtual on `Control`
that every ancestor would receive is a behaviour change to every existing `OnKeyDown` override at once
- `TabControl`'s Left/Right cases would start running when a *child* has the focus, moving a selection
the user did not touch.

D3 is kept because the argument is part of the record: its first reason - the cost - is right, and D20
pays it knowingly. Its second reason is wrong, and that is the part worth keeping close to the shape
that replaced it.

**The `TabControl` hazard belongs to a mechanism this design does not use.** Routing `OnKeyDown` up
the tree would indeed make `TabControl`'s Left/Right cases fire from a control that was never meant to
see the event. Routing `OnInputCapture` and `OnInputBubble` up the tree does not: the focused control
still receives `OnKeyDown`, and only the focused control does. Ancestors see the event solely through
those two virtuals, whose default bodies raise a null delegate, so a control's own `OnKeyDown` cannot
fire because an ancestor was on the path. The correction is stated rather than the argument deleted,
because a reader who found D3 gone would reasonably assume the hazard it described had also gone.

**D20. Participation is a virtual on `Control` and a handler pair, the convention every other event on
`Control` already uses.** The shape is in 3.3. A subclass that wants the event overrides the virtual;
application code that wants to watch a control subscribes with `AddInputCaptureHandler` or
`AddInputBubbleHandler` and disposes the token. That split is what makes participation answerable in
both the subclass case and the application case, and the disposable token is what makes "capture for
the lifetime of one gesture" a `using` scope rather than a second container - the case D3's interface
could not answer at all, because a type either implements it or does not.

The precedent D3 weighed is on the record: [SELECTION-PLAN.md](SELECTION-PLAN.md) chose virtuals on
`Control` "to avoid casts and interface dispatch, and be AOT friendly", and that was right there
because every selectable control implements the contract. D3 read the difference - very few controls
participate in routing - as an argument for an interface. It is an argument for keeping the default
bodies empty, which D4 already requires, not for a second mechanism. D3 closed by calling a single
virtual "a legitimate fallback - but a decision to take deliberately, with a measured NativeAOT delta,
not by default". That decision was taken deliberately, and the measurement is still owed; section 7
says so.

### 3.4 Where the window and the host sit

Above the root, and distinct from it. The window's menu bar is a control that the host holds directly
(`UiHost.MenuBar`, `UiHost.cs:658`) and hit-tests between the overlays and the root
(`UiHost.cs:3017-3020`); a window shortcut is not a control at all; the selection is a host object,
not a node. So the path is root -> target, and the host and the window are two tiers above it. Each of
them sits on both sides of the path, which is why the ladder has six rows and each tier appears twice.
The DOM's `document` has exactly that shape.

Two decisions (D17, D18) are about where a tier sits and what it may claim. D25 at the end of the
section answers where a popup's separate tree hangs on this ladder.

| Tier | Runs | What lives there | Why there |
| --- | --- | --- | --- |
| Input sinks | before everything | `IInputSink`: open menus, popups, input blockers | A stack, not a tree. A popup's tree is a different root, and the sink row says *whose* key it is rather than delivering it; the popup's path itself sits inside the host tiers and ahead of the window's |
| `Host, capture` | outermost tier, before the path | the input that **manages** the selection (**D17**) | The host's entry point is what the platform calls, and it is where a press that begins, extends or clears a selection is decided |
| `Window, capture` | next, still before the path | Alt+mnemonic; menu accelerators (**D5**); focus traversal (**D4**) | Native platforms answer these before the focused view, and on macOS they cannot be made to answer later. Tab answers here for the same reason: `TabControl`'s `Key.Tab` cases (`TabControl.cs:304`, `:309`) are unreachable because the host answers Tab before the tree |
| Path | capture down, bubble up | controls; the target's own handling runs inside the bubble pass | The subject of the document |
| `Window, bubble` | after the path | window-level defaults for anything the tree declined - nothing today | Window-level defaults, after the tree has had its turn |
| `Host, bubble` | last | the commands that **consume** the selection (**D17**, **D18**); the application-wide handlers for a context menu | A focused control may own these for its own caret, so the aggregate waits until it has |

**D4. The capture pass is opt-in, rare, and has three named owners.** Alt+mnemonic, modal scope, and
focus traversal. A default body that claimed anything, or an interface with a useful default
implementation, would let everything eventually grab a key in the pass: the panel that wants the arrow
keys "so scrolling works" because handling them on the child was more work, the form that wants Enter,
the container that wants Escape. The evidence is in the tree already: `Tab` is answered by the host for
focus traversal, so `TabControl`'s answer to Tab is dead code. Overriding a capture virtual, or
subscribing a handler to one, has to stay a declaration a container or an application makes on purpose.

**D5. Accelerators are window-tier capture, not a late default action.** The DOM's ordering would put
them last: a text box that handles Ctrl+S wins, and the accelerator is the browser's default when
nothing did. That is a defensible design, and it is not available here, for a platform reason: AppKit
dispatches a menu item's key equivalent before the view ever sees the key
(`AppKitApplicationBackend.cs:594-595`), and the backend's answer is to feed the editing accelerators
*back* into the host with a synthesized `Modifiers.Control` (`AppKitApplicationBackend.cs:597-606`). An
accelerator that ran last on Windows and Linux would run first on macOS, so the same application would
have two behaviours. Keeping accelerators in the capture pass matches every native platform and keeps
one story. What it does not decide is whether a *disabled* item still claims the key - that is D24.

**D24. A disabled menu item does not claim its shortcut, and the key carries on down the chain.** This
reverses the older rationale - "a greyed-out command must not silently do something else" - and the
reversal is recorded rather than swapped in quietly, because the old argument was sincere. Three
reasons replace it. First, the DOM has no accelerator space for a disabled command: a disabled element
leaves the tab order and its handlers do not run, so nothing in the model being followed says a command
that cannot act still owns a key. Second, a disabled item that swallows a key is the "every observer is
a swallower" problem D1 fixes, one layer up and in menu form - the key vanishes with no flag set
anywhere the tree can see it. Third, the case the old rationale protected, an application that wants a
key *blocked* rather than *handled*, is what `PreventDefault()` is for, said deliberately by a control
or handler that means it and readable by whoever debugs it next.

What happens to the key is that `MenuBar.TryInvokeShortcut` lets the search carry on past a disabled
item and answers "not mine" when nothing enabled matched (`MenuBar.cs:90-95`), so the key continues
from `Window, capture` into the tree exactly as if the shortcut did not exist. If nothing in the tree
claims it, nothing happens - the same outcome the disabled command produced before, without the key
disappearing on its way there. A shortcut is therefore a window-tier claimant that loses to nothing but
its own disabled state, rather than a key only the menu bar may answer. Section 8 records the
measurement that confirmed it on two of the three hosts.

**D6. The selection is the host's, and it is reached last for the commands that consume it.** A
selection spanning controls is scope, not an element - the nearest thing this toolkit has to
`document.getSelection()`. Consuming it - Copy, Select All - belongs where the context menu already
puts it: after the control, after the application's handlers, at `Host, bubble`, because a focused
control may have a caret of its own and a text box is allowed to copy that. Pressing Ctrl+C over a
three-control selection reaches the host through the bubble having been declined by everything nearer,
which is the ordering the context menu's fallback already has (`UiHost.cs:2011`). Reaching it *last for
commands* is not the same as *last for everything*: the input that manages the selection is claimed
first, at `Host, capture`, and that is D17.

**D17. The host is a tier with two sides - `Host, capture` and `Host, bubble` - and its capture side is
narrowed to the input that manages the selection.** With no selection, the host has nothing to say and
both sides pass straight through. With one, the two halves of the job land on opposite ends of the
path:

- **`Host, capture`: managing the selection.** The pointer presses, moves and releases that begin,
  extend, clear or drag it, and the keys that destroy it. This is the user's instinct and it is right:
  while a selection exists, the selection is what a press *means*, so a control must not be able to
  swallow the press that was going to extend or clear it. `ProcessMouseDown` decides whether a press
  starts a selection and starts the drag *before* the control under the pointer is told about the
  press (`UiHost.cs:1595`, `RunHostCapture` at `:1651`), and that call sitting where it does is the
  rule rather than an accident of where it was convenient.
- **`Host, bubble`: consuming it.** Copy, Select All, and the rest of the commands. A focused control
  may legitimately own these for its own caret, so the aggregate is offered them only after the tree
  has declined. Ordering them first instead would take Ctrl+C away from every text box on the screen
  the moment anything else is selected. Which of the two owners a command lands on is D18.

`Host, capture` is outermost, which puts it in front of `Window, capture` and therefore in front of the
menu bar's accelerators - and that needs a rule rather than an apology, because otherwise a selection
could shadow Alt+F. The rule is that the set it may claim is **closed**: the pointer input that
manages the selection, and the keys that destroy it, and nothing else. Not an accelerator, not a
mnemonic, not a bare letter. A key outside that set passes through to `Window, capture` untouched,
which is why the ordering cannot produce the conflict: Alt+F is not in the set. The window tier's own
set is closed too - Alt+mnemonic and the menu accelerators - and the two barely intersect in practice.

That the host is outermost is faithful to how the platform calls in rather than a claim of seniority:
the host's entry point is the method the platform calls, and the window's menu bar is a control the
host consults. What keeps the nesting from *mattering* is the closed set: on macOS AppKit already
answers a menu key equivalent before the process sees it, so a selection there can never shadow Cmd+F,
and the closed set is what makes the same true on Windows and Linux. The order alone would be a
behavioural difference between backends; the order plus the set is one rule everywhere.

The case that looks like a conflict and is not: a selection is active when a menu shortcut fires. The
key is outside the host's set, so it reaches the menu and the selection is neither managed nor
disturbed by it. A selection stays painted and intact while a menu is open, and a menu item that
consumes it consumes it the way the keyboard would - on macOS the Edit menu's Copy is literally Ctrl+C
handed back to the host (`AppKitApplicationBackend.cs:597-606`), so it arrives at `Host, bubble`
through the same chain, under the same ownership rule, and no application hears a different answer
than it would from the key.

**D18. Ownership decides which side of the host a command lands on: a selection confined to one
control belongs to that control, and one spanning controls belongs to the host.** This rule is what
`Host, bubble` applies, and it is what makes D17's split safe in the two cases a user hits on the first
day. With the caret inside one text box, the box owns Copy and `Host, bubble` is never reached - the
identity the user expects. With a selection spanning a label and two text boxes, no single control owns
the whole, so the host does.

The rule has a consequence the implementation honours: **a control may claim a consuming command only
when it actually performed it.** `TextBox.OnKeyDown` claims Copy with `e.Handled = Copy()`
(`TextBox.cs:1103`) and Cut the same way (`:1110`), so a box with nothing of its own to copy leaves the
key to whatever owns the selection instead of stopping the bubble. Paste is the deliberate exception
and is claimed either way, because the focused field is the target of that request
(`TextBox.cs:990-993`). The aggregate is therefore reachable from the keyboard, which is the point of
the whole arrangement; "the aggregate wins" and "the focused control wins" are both wrong in a case the
user will hit on the first day, and only ownership tells them apart.

**D25. A popup's tree is a path on the window's ladder - inside the host tiers and ahead of the window
tiers - and a press into it is the window's to route, not the popup's host alone.** This is both halves
of the popup case.

**Where the path sits.** The host still receives the key - no backend popup takes the keyboard - and
the popup's path is threaded between the owner's two host tiers and the window's tiers:

```
Input sinks, newest first   answers whose key this is; delivery happens at the popup's path below
Host, capture               owner
  Host, capture             the popup's own host, for the popup's selection
    popup capture pass      content root -> the popup's focused control, inclusive
    popup bubble pass       the popup's focused control -> content root; its own handling inside it
  Host, bubble              the popup's own host
Window, capture             owner - reached only for a key the popup declined
  the window's path         the window's own tree, only for a key the popup declined
Window, bubble
Host, bubble                owner
```

**The sink row names the path; it does not deliver.** `PopupInputSink.ProcessKeyDown`
(`PopupInputSink.cs:99`) answers with `NamesPath`, `PathHost` and `PathTarget`, and
`RouteSinkKeyDown` (`UiHost.cs:2130`) does the delivering. Nothing is raised from inside the sink, and
that is what keeps one owner of the delivery: a sink that called `Target()?.RaiseKeyDown(...)` itself
would deliver into the popup's tree before any owner tier ran, which is the order this arrangement
exists to avoid. What the sink decides besides ownership - Escape belongs to the popup whether it
closes on it or not, Tab cycles the popup's tree, an outer popup declines while a nested one is up
(`PopupInputSink.cs:99-146`) - is popup policy rather than transport, and it is answered where the
key is named.

Two constraints decide the position, and they hold at once. **Ahead of the window tiers**, because a
key the popup takes must not be seen by the menu bar or an accelerator: a key the popup's focused
control declines is answered false rather than swallowed "so that the platform still turns it into
typed text", and only such a key "still reaches the window's menu bar and shortcuts"
(`PopupInputSink.cs:31-36`). Writing the popup into the path row instead would let Alt+F beat a text
field inside a popup - a silent behaviour change in the wrong direction. **Inside the host tiers**,
because the owner's capture side sees a press that landed in a popup's tree, so a window-level capture
handler intercepts a popup it did not open.

**Two hosts, so the ladder has to say which tiers run.** A popup has its own `UiHost` -
`Win32PopupWindow.cs:53`, `AppKitPopupWindow.cs:46`, `Gtk4PopupWindow.cs:72` each construct one, and
the Win32 one takes only the services from the window's host (`Win32PopupWindow.cs:263`). So the ladder
above has two `Host, capture` and two `Host, bubble` positions, and the rule is that the **owner's wrap
the popup's path**
while the **popup's own sit inside it**: the popup's capture side manages the popup's selection at the
moment the press arrives, and its bubble side is where the popup's own consuming commands are reached
(`UiHost.RoutePopupKeyDown`, `UiHost.cs:2411`) - the duties a `TextBox` inside a popup needs.
Application-wide handlers stay with the owner: a control inside a popup is an implementation detail of
the popup, and an application that subscribed to its own host should not hear about it twice.

**The pointer half is the crossing.** A popup has its own host, so without the crossing a press in a
popup's tree would be handled wholly by that host and the owner's tiers would never see it:
`Win32PopupWindow.cs:577` and `:582` are the popup host's `ProcessMouseDown`/`ProcessMouseUp`, reached
from the popup's own window procedure. So the owner's `Host, capture` and `Host, bubble` wrap the press
(`UiHost.cs:1735`, `:1763`), which is how a window-level capture handler comes to see a press in a
popup it did not open, and how a modal layer holds a press aimed at one. What stays the popup's is
what belongs to the popup - its own host tiers, for its own selection, and its tree's own path.

**The owner's capture side runs on that press and leaves the selection alone.** This is the one place
D25 and 4.3 pull against each other, and 4.3 wins: the context menu is a popup whose command is *about*
the selection, so a press on its Copy row is a press that means "pick this command for the selection",
and a press that cleared the selection first would destroy exactly the text Copy reads. A drop-down
opened over a selection is the same shape. So the tier's answer on a press that landed in a popup is
that the press is not the owner's to manage - no owner selection begins, extends or clears - and what
the tier owns there is the modal hold. That also keeps the two copy routes the same command: Ctrl+C
reaches `Host, bubble` without ever touching this tier, and the Copy row must copy the same text
through a press that does touch it. D17's closed set is about what may pre-empt a window key, which a
popup's press does not; the popup crossing is what D25 adds, and it adds exactly these two things - the
hold, and a tier that declines to manage.

- **The path root is the popup's content root, not the window's.** One `UiHost.FocusedControl` is shared
  by both trees, and `PopupInputSink.Target()` (`PopupInputSink.cs:247`) is what makes that orderly:
  the popup's own focused control when it has one, else the first tab stop inside the content, else the
  content itself when it is focusable. `Dispose` (`:215`) hands the focus back to the anchor when it
  still can, and clears it rather than leaving one pointing into a tree nobody can see. The window's
  control tree is therefore **off the popup's path** - not below the popup, absent from it - and a
  capture handler on a window control does not see a key the popup received.
- **It is the innermost popup that holds the keyboard.** `FindSinkForKeyDown` walks the sink stack
  newest-first (`UiHost.cs:2729`), and a `PopupInputSink` declines while a popup opened inside it is up
  (`PopupInputSink.cs:112-115` for presses, `:162-165` for releases). "The popup" therefore means the
  top of a stack, and the rule is written for a stack rather than for one popup.
- **The popup's tree gets no window tier of its own.** No `Window, capture` and no `Window, bubble`
  belonging to the popup: a popup is not a window here, and the window's pointer positions are empty
  for the same reason (D19).
- **What "the owner sees it" excludes, exactly, and where a modal has to stand.** What wraps the
  popup's path is the owner's **host** tiers; the owner's `Window, capture` runs after it, which is what
  keeps accelerators losing to the popup, and the window's control tree is only entered when the popup
  declines a key. So a modal scope that has to cover a popup cannot live only inside its own
  container's capture pass, and the two halves are not the same rule:
  - **Keys** can be claimed at the host tier *or* by being an `IInputSink`, which is above everything.
    An `Overlay` is a modal that is a sink (`Overlay.cs:32`), and it stops a key reaching a popup's
    tree.
  - **Presses** can only be claimed at the host tier. The sink chain carries keys and typed text and
    nothing else - `IInputSink` has `ProcessKeyDown`, `ProcessKeyUp` and `ProcessTextInput`
    (`IInputSink.cs:43`, `:57`, `:63`) and no pointer member - so an `Overlay` blocks a popup's keys and
    not its presses. For the half D25 exists to answer, the host tier is the only route.

  That is a rule the implementation has to honour rather than a preference: a modal written as a
  container capture handler alone will not see a popup at all, and a modal that is only a sink will see
  its keys and not its presses. Both sides are worth a test.

**"Holds the focus" is the logical truth, not the physical one.** No backend popup takes the keyboard:
Win32 shows the window without activating it, AppKit's popup window cannot become key or main, and
GTK4's popover hands keys back to the window that owns them (`PopupInputSink.cs:9-12`). The keys keep
arriving at the owning window, and `PopupInputSink` is what carries them into the popup's tree. An
implementer who reads "the popup holds the focus" as a native claim will look for a way to focus a
popup window and will not find one.

**All of D25 assumes the popup takes input, and a display-only popup does not.** A popup that takes
neither keys nor presses never takes the focus, so it never becomes a path root at all: its sink is not
registered, `FocusContent()` never runs, and the owner's routing proceeds as though the popup were not
there. Recording that as a clause rather than leaving it to be inferred is the point - not every popup
is a path root, and a tooltip-like popup is the counter-example. See the follow-up at the end of
section 9; nothing about it is designed here.

**D26. An inert subtree is off the route as a subtree, not gated at the leaf.** Before this, a
disabled control was on the path like any other: `Raise*` refused to *act* for it, so its own handling
did not run, but its handlers did - and so did the handlers of everything inside it. That is a gate at
the leaf, and it says the wrong thing: a control the user cannot reach still hears every key aimed at
its contents. The rule is the sharper one - a disabled control, and everything inside it, is completely
inert - so the route is cut instead of gated:

- the **capture walk stops before the first inert node** and remembers where, so that node's capture
  handlers do not run and neither do the handlers of anything between it and the target;
- the **bubble walk starts at the node before it**, which is the first reachable control on the way
  back up, so the same subtree is skipped there too;
- `RouteCapture` returns that bound and `RouteBubble` takes it, so it is one scan of the one pooled
  path and no second path is built (`UiHost.Route`, `UiHost.cs:2465`);
- `InputEventArgs.Target` is *not* rewritten. A target inside an inert subtree is simply never visited,
  so the legacy virtual - dispatched only where `e.Target` is the node running the pass - is never
  dispatched for that event at all. Nothing has to know the target was unreachable to get the right
  answer.

`EffectiveInert` is the condition rather than `EffectiveEnabled`, because the rule is about what can be
reached: it is true for a control that is inert and for one that is disabled, it is inherited down the
tree, and disabling a control is what most often produces it. `Control` carries both states and they
are not the same statement - see `Inert` in [DEVELOPER-GUIDE.md](DEVELOPER-GUIDE.md). The visible
behaviour change is that a handler inside a disabled subtree no longer fires, on either pass; an
application that was relying on one to observe input aimed at a disabled subtree has to put its
handler above the disabled control instead.

## 4. Mouse

Three of the shapes genuinely differ from the keyboard: targeting, pointer capture, and hover.
Targeting is one line (2.1); capture overrides the path but not the ladder; hover is not routed at all.
The context menu and drag and drop are the two existing proofs of the ladder's shape - each with its
own caveat, stated where it belongs.

### 4.1 Pointer capture is a path override

"Pointer capture" is `CaptureMouse`, not the capture pass - section 1 names the two separately and
says why.
It is real and in use (`Button.cs:164`, `ColorPicker.cs:846`, `ColorPicker.cs:1164`), and the host sets
it on *every* press as well (`UiHost.cs:1585`), so the pressed control keeps receiving moves and the
release even when the pointer leaves it. In this model that is not an exception to routing; it is an
input to it:

```
target = _captured ?? HitTest(location)
path   = target and its ancestors
```

Pointer capture changes the second line and nothing else. It is not a tier skip: `Host, capture` and
`Window, capture` have already run by the time the target is chosen, and `Window, bubble` and
`Host, bubble` still run when the tree is done with the event. A capture that took the host's tiers
with it would be a fourth input mechanism hiding inside the second one.

Three decisions fall out, and they are the interesting part.

**D7. A captured control's ancestors stay on the path.** Pointer capture overrides *which* control is
the target; it must not remove that control's containers from the walk, or a drag that escapes a panel
would be invisible to the panel and to any modal scope above it. The DOM's `setPointerCapture` behaves
the same way for the same reason.

**D8. Pointer capture does not suppress the capture pass.** A modal dialog that captured the pointer
must still be able to see a press its child is about to receive; ending the dispatch on behalf of a
pointer capture is how a keyboard trap becomes a pointer trap as well.

**D9. A lost pointer capture ends the path, and does not synthesize a release.** `ProcessCaptureLost`
(`UiHost.cs:1830`) clears the capture without raising a release, and its remark says why: the platform
owns the gesture, and a control told its drag ended would act on an ending the user never performed.
The routing layer must not "helpfully" deliver a release to close the gesture - the comment there is a
bug fix, not an oversight.

**Each backend ends the capture at its own handoff to the platform.** The three cases are the same
situation - the press becomes a platform gesture and the release will never come back - so each one
clears the capture at the point where the handoff happens, before the gesture starts:

- **Win32**: `BeginSystemDrag` (`Win32WindowBackend.cs:1363`) calls `ProcessCaptureLost` (`:1372`)
  before `ReleaseCapture`, on the ground that "the handoff is the one
  case we know is coming". `WM_CAPTURECHANGED` (`:2083-2090`) is the second and more general route -
  another window took the pointer, or it was given up without a release on this side - and both clear
  `_pressActive` as well as the capture.
- **AppKit**: `PerformWindowDrag` calls `_view.NotifyPointerHandedOff()` before
  `performWindowDragWithEvent:` (`AppKitWindowBackend.cs:617-619`), and that sets a flag and calls
  `ProcessCaptureLost` (`AppKitSkiaView.cs:834-838`). The flag also makes a mouse-up that does arrive
  after the handoff be dropped rather than routed (`AppKitSkiaView.cs:793-802`): it ends a press the
  platform finished, and the control under the pointer never saw the press that would make it
  meaningful.
- **GTK4**: `Gtk4WindowBackend` calls `_view.ReleasePressToPlatform()` right after `begin_move`
  (`Gtk4WindowBackend.cs:584-589`) and after `begin_resize` (`:620`), which resets the click gesture -
  emitting `GtkGesture::cancel`, so the notice travels through the same `OnCancelled` handler as a
  cancel GTK raises itself (`Gtk4SkiaView.cs:1190-1212`). A release that still arrived after the reset
  no longer matches a tracked press, and GTK reports it as an unpaired release rather than delivering
  it as this press's ending.

Section 8 records what has been measured about this and what has not: the handoff is implemented on
all three, the macOS one was measured, and whether any compositor or macOS version actually withholds
the release is still an open question rather than a proven one.

### 4.2 Hover and enter/leave

Hover is the one pointer path that is derived rather than routed, and it is the first of the two places
where the ladder does not apply. `SetHovered` (`UiHost.cs:1848`) builds the ancestor chain from
`Control.HoverIncludesChildren` (`Control.cs:1848`) and raises leave deepest-first and enter
shallowest-first (`UiHost.cs:1884-1899`). That is the right shape and it stays.

**D10. Enter and leave are state, not routed events - they are not on the ladder at all.** They get no
capture pass, no `Handled`, and no `DefaultPrevented`, and no tier sees them. A container cannot stop
propagation for "the pointer entered my descendant": the answer is a property of where the pointer is,
not of who acted on it, and an enter/leave pair that could be refused is how a toolkit ends up with a
control that keeps its hover highlight after the pointer has left. The chain is computed by the same
helper the paths are - `RentInputPath` at `UiHost.cs:1862` - so the tree has one definition of "the
ancestors above this control".

**D11. Hover keeps tracking while a pointer capture is held, and that is a known inconsistency to
keep.** A held button that is dragged out of receives move events from the pointer capture while the
hover chain already reports the pointer as having left it. It is observable, and the alternative -
freezing hover for the duration of a pointer capture - would take the highlight off every other control
for as long as the user holds the button down. Named here so that it is not later "fixed" as a bug in
the routing layer.

### 4.3 The context menu - the proof

`UiHost.ProcessContextMenu` (`UiHost.cs:1972`) is proof of concept become production: the control, then
the host's handlers, then the selection's Copy, with `Control.RaiseContextMenuOpening`
(`Control.cs:662`) walking to the nearest ancestor that has a handler. Control, then application, then
the host-level aggregate: that is the ordering the ladder applies to every event, and the context menu
is where it was worked out.

It is also the second exception to the ladder, and the honest way to say it is that the context menu
has the two tiers and does not have the path: it looks up the nearest ancestor with a handler rather
than walking every ancestor, and it is entered from the platform's own message rather than from a
routed press. That is deliberate. Expressing it through the path would mean every ancestor between the
control and the one with a menu, which is a different answer for a menu that is built by inheritance
rather than watched. If the path could not express the context menu at all, the path would be wrong;
the path expresses the *tiers* exactly, which is what the proof was for.

### 4.4 Drag and drop

`DragDropRouter` walks upward from the hit control until a container accepts the payload,
treating `DragDropEffects.None` as "declined, ask my parent" (`DragDropRouter.cs:149`). That is a bubble
pass with an accept predicate, and it is the second proof of concept. It is not on the ladder at all:
drag and drop arrives through the feature's own router rather than through the host's pointer entry
points, so it borrows the shape without needing the tiers - and it does not need the capture pass,
because a drop target has nothing above it that must act first. It also shows that the shape works
without any member on `Control` - the whole feature is a package with per-control state in a
`ConditionalWeakTable` ([FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) section 5.6).

It still has its own `HitTest` (`DragDropRouter.cs:231`) rather than sharing `RentInputPath`, so the
tree has two definitions of "the ancestors above this control" - the host's for routing and hover, the
feature's for a drop. Merging them is open work, recorded in section 9; nothing about the shared walk
depends on it.

### 4.5 The click gesture

A click is not a routed event and not a tier: it is a reading of one press and one release, made once
by the host and raised once, at the control the press landed on.

**D27. `Click` is raised by every control for a press and a release that make one, and the host
decides whether they do.** It used to be `Button`'s - and `SplitButton`'s and `ToggleControl`'s -
private business, while `AddClickHandler` sat on `Control`. That is the shape the virtual DOM cannot
survive: `ExtensionCatalog.ReadHandlerPairs` builds a node property from any public `Add`/`Remove`
handler pair on `Control`, so `new VPanel { Click = ... }` compiled, ran, and did nothing at all. A
gesture that only some controls have is a gesture no caller can rely on, and the failure is silent,
which is the worst version of it.

What the host contributes is the part no control can know: which press a release belongs to (the
capture), how far the pointer travelled (a release past `DragThreshold` is the end of a drag, so a
scrollbar thumb or a splitter does not also click), and how many clicks the platform counted the press
as (`GetDoubleClickTime` and `SM_CXDOUBLECLK` on Win32, `NSEvent.clickCount` on macOS, the GTK4 press
count on GTK), which is what the release carries so a control can raise `DoubleClick` without a clock
of its own. The gesture is not left-button only: a right click raises `Click` with
`MouseEventArgs.Button` set to `MouseButtons.Right`, and the context menu is that click event's
default action. The host therefore suppresses the platform's context menu request when the click
event's default was prevented (or handled), and raises no context menu opening events or menu for
that gesture. What the control contributes is the part the host cannot know: `IsClickPoint` for a control
with regions of its own - `SplitButton` excludes its arrow - asked at both ends, so a gesture that
starts in one region and ends in another is neither; and `CancelClick()` for a control that throws the
press away, as a button does when the pointer leaves it.

It is raised at the target only, and that is deliberate rather than a gap in the ladder. **D10** says
enter and leave are state; this says a click is a fact about one control, not a notification to its
ancestors: a container is not clicked by a click on its child, and a handler that wants a click
anywhere inside itself asks for it on the child or makes the child `Inert`, which takes it out of the
hit test so the press reaches the container behind it. The keyboard takes the same road where it has
one - Space and Enter raise the click through `RaiseClick()`, because a key activation has no
pointer gesture to speak for it - and a control that wants both to agree overrides `OnClick`, which
is where `ToggleControl` applies `AutoCheck`. Both roads deliver `MouseEventArgs` to the handler:
the pointer gesture carries the release's location, button, modifiers and click count, while the
keyboard activation carries empty pointer data aimed at the control.

## 5. Taking part, and who already does

### 5.1 Three routes in, and which to use

There are three ways code meets the layer, and they answer different questions.

| Route | Written by | For |
| --- | --- | --- |
| `AddInputCaptureHandler` / `AddInputBubbleHandler` | application code | watching or answering one control's events, for as long as a token lives |
| `OnInputCapture` / `OnInputBubble` override | a control's own author | a control that participates by nature |
| `IInputSink`, or the host and window tiers | the library | owning the keyboard above the tree - an open menu, a popup, a modal, an accelerator |

The disposable token is what makes the first one a scope rather than a second container:

```csharp
using var capture = dialog.AddInputCaptureHandler((sender, e) =>
{
    if (e is KeyEventArgs { Key: Key.Escape })
    {
        e.StopPropagation();       // nothing in the dialog sees it, and nothing behind the dialog does
    }
});
```

Capture for the lifetime of one gesture is a `using` block; capture for the lifetime of a dialog is the
dialog's own field. Neither needs a second type, which is what D3's interface could not offer, because
a type either implements an interface or does not.

The two routes compose rather than compete: the virtual's default body raises the handlers, so an
override that calls `base` runs the subscribers inside it and an override that does not suppresses
them. That rule, and the "a capture must have a case where it leaves the event alone" that keeps a
container from becoming a keyboard trap, are in [DEVELOPER-GUIDE.md](DEVELOPER-GUIDE.md)'s Input
routing section.

### 5.2 Who in the library already does

- **Window tier**: `MenuBarView.ProcessKeyDown` (`MenuBarView.cs:95`) for Alt+mnemonic and
  `MenuBar.TryInvokeShortcut` (`MenuBar.cs:66`) for accelerators, both reached from
  `RunWindowCapture` (`UiHost.cs:2214`); focus traversal is the same method.
- **Host tiers**: `RunHostCapture` (`UiHost.cs:1651`) for the selection-managing press, `RunHostBubble`
  for the key commands (`UiHost.cs:2258`) and for the context menu (`:2011`), plus the two popup
  crossings (`:1735`, `:1763`).
- **Sinks**: `Overlay` (`Overlay.cs:32`), `MenuView` (`MenuView.cs:493`) and `PopupInputSink`
  (`PopupInputSink.cs:99`), the last two as `IInputPathSink`.
- **A control that overrides `OnInputBubble`**: exactly one - `MenuView` (`MenuView.cs:558`), whose own
  share of a key - arrow keys, Home and End, Enter, Space and the mnemonics - runs from the bubble pass
  after the control it hosts has declined. It is the only `OnInputCapture` or `OnInputBubble` override
  in `src/`, and it is the shape a container would copy.

## 6. What does not change

The layer is additive: nothing in the control tree had to move for it. The per-control `OnKeyDown`
overrides are numerous - 19 files, 22 overrides - and not one of them knows the route exists.

**D12. The legacy path runs unchanged at the target.** The target's `RaiseKeyDown` ->
`OnKeyDown` is called with the same args type, from the bubble pass's default body at the node that is
the target - through `RaiseKeyDown` rather than `OnKeyDown`, so the `EffectiveInert` gate still
applies - and `e.Handled` from an application handler still implies `DefaultPrevented` there. A control
that overrides `OnKeyDown` and sets `e.Handled` needs no change: its override is what the default
bubble body dispatches, and the bubble handlers around it are the only thing that appeared. No control
needs a change to keep behaving as it does, which is what made each part of the layer independently
shippable and what keeps a new control from having to know about the route at all.

**D13. Only the target receives the legacy override. Ancestors receive the new virtuals and nothing
else - with the wheel as its one carve-out.** Extending `RaiseKeyDown` to ancestors would make every
existing override fire from controls that were never meant to see the event, and `TabControl`'s
Left/Right cases are the concrete example of what that breaks. This is not a rule the walk has to be
careful about - it is structural. The default body only dispatches the legacy virtual when
`e.Target` is the node it is running on (`Control.cs:4278-4281`), so an ancestor cannot reach it by
construction, and a future edit to the walk cannot reintroduce the hazard without deleting that test. A
control participates in the bubble by overriding `OnInputBubble`, or by having a handler subscribed to
it, never by having its `OnKeyDown` called from above.

**The carve-out is the wheel, and it keeps the shape the containers were written for.** The rule above
holds for keys and for every other pointer event. It does not hold for the wheel, because the wheel's
handling was never a per-target decision: `Panel`, `ScrollBar`, `VirtualList`, `TabControl` and the rest
act on `OnMouseWheel` as *ancestors* of whatever is under the pointer, and a wheel over a label inside a
scrolling panel has to reach the panel. So the wheel travels the same capture and bubble passes as
every other event, and the default body of `OnInputBubble` dispatches `RaiseMouseWheel` at every node
on the bubble pass instead of only at the target. The gate is the
`e.Kind != InputEventKind.PointerWheel` test in that body, and it is the only place an ancestor reaches
a legacy virtual. This is not a second mechanism: the containers were written for it, and moving them
onto `OnInputBubble` would break every application control that overrides `OnMouseWheel` for the same
reason. A `Target`-only wheel is not merely a preference either: it fails the existing wheel suite,
because a panel with no vertical range stops scrolling horizontally once the ancestor walk is gone. The
behaviour is preserved rather than chosen, and moving the scroll containers onto `OnInputBubble` would
delete this carve-out rather than add to it.

**A control handles a given key in one place, and that is now a consequence rather than a
convention.** `OnKeyDown` is where a control's own handling of a key lives because it is the only place
it can fire - the dispatch reaches it at the target and nowhere else - and `OnInputBubble` overrides are
what a container uses to act on behalf of its descendants. A control that wrote the same key into both
would act twice, and controls are not written that way; the mechanism is what makes that true rather
than a rule someone has to keep in mind.

## 7. Feature cost

[Rung 1](FEATURE-COST-POLICY.md) - zero cost by construction - for the routing itself: the path, the
passes and the flags live in `UiHost` and in the event args, both of which every application already
retains, and they add no new reachability - the code runs on input the host already receives. The
retained additions are the event-args base type, which the host names in its own signature, and the
two virtuals and their handler pairs on `Control` - the same cost `KeyEventArgs` already carries, and
the cost [FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) section 3 describes for a member on a
retained type.

**The cost policy does not govern this member, and that is the policy's own scope, not an exception
taken from it.** [FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) is about features: section 1 states
the question it answers - how Kolvir adds features "without taxing the applications that do not use
them" - and every test in it asks whether the trimmer can prove a feature unreachable for an
application that did not opt in. **There is no application that does not route input.** Every
application that runs a window uses this, so there is no un-opted-in application to protect and no
reachability question to answer. Section 5.5's first exception says the same thing in the policy's own
words: "The control cannot work without it. Core behaviour is not optional and does not belong behind
an opt-in. A text box that cannot accept typing is not a feature." Routing a key or a press to a
control is that kind of thing, which is why D20 puts the virtuals on `Control` rather than reaching for
the interface section 5.5 would otherwise prescribe. Read that way, the interface was the mechanism
that needed justifying, not the virtual.

**The cost is still real and is reported rather than argued away.** A virtual costs a slot on **every**
`Control` subtype, whether or not it participates, where an interface costs per *implementer* - that is
the price D3 identified correctly, and D20 pays it for one mechanism instead of two and for the
participation rules in 5.1, which an interface could not express. What bounds it: the two delegate
fields are null until subscribed and the default bodies are a null check and an invoke, so a control
with nothing subscribed allocates nothing beyond the fields themselves, and the slots are inherited
from `Control` rather than added per subtype.

The obligations on any pull request that grows this layer:

- report the measured NativeAOT delta on the `Kolvir.Minimal` fixture - the expected delta is two
  virtual slots and their delegate fields on `Control`, where an interface would have cost per
  implementer, and it needs a number rather than an expectation. It has not been reported yet, and
  D20 says so;
- state which rung each step sits on if any step diverges;
- say in the pull request that the policy's first exception applies, rather than that section 5.5's
  interface rule was departed from - the distinction is what stops a later reader reopening it;
- do not move the routing into a feature package. Unlike drag and drop, this is not optional telemetry
  or a rare capability: if the host does not route, nothing can opt in, and putting the seam in a
  package would mean every application has to name it to get a key press.

## 8. Risks, and what has been measured

**A routing layer is easy to design and hard to prove.** This is the risk that matters, and the
codebase says so in its own comments: `ProcessCaptureLost` exists because a pointer capture outliving
its press meant "the window dragged by its own drag region stops scrolling until something else presses
and releases inside the UI", which is a bug found on hardware, in a combination nobody wrote a test
for. The equivalent failure mode here is a node that stops propagation in the capture pass in a
situation the author did not picture - a menu that stays open, a popup that closes during the walk, a
control removed by a handler - and the symptom is a key that stops doing anything in one control, on
one platform, after a sequence of three actions.

The mitigations are structural rather than aspirational:

- the path is computed once per event and is not mutated during the walk, so a handler that moves the
  focus or closes a popup cannot make the walk visit a node twice or skip one. The path is a buffer
  on the host rather than a fresh array, so the walk reads a buffer that only a *nested* route could
  write, and a nested route gets a buffer of its own - see **Performance** below;
- the walk finishes the path it started: a node a handler detached mid-walk is still on the buffer and
  is still offered the event, because nothing recomputes the path under a handler's feet. What a
  handler *can* do is make a node it has not reached yet inert - by disabling it, or by setting
  `Inert` - and the walk then cuts the path there rather than gating the leaf: the capture pass stops
  before that node and the bubble pass starts after it, so the node and everything below it receive
  nothing on either pass (**D26**, 3.1). A node made inert after the passes have already visited it
  still runs its handlers, and the `EffectiveInert` gate inside `Raise*` is what stops it acting (3.3).
  A buffer is cleared past the path before it is reused, so one that outlives the tree it was filled
  from does not keep a detached control alive (`RentInputPath`'s remark, `UiHost.cs:2510`);
- the sink stack is still re-read live, because a sink that handles a key may close the popup whose
  sink it is and take itself off the list mid-walk (`UiHost.cs:2743`) - the one place the existing
  code already pays for reentrancy and the layer must not undo it.

**A parent that swallows a key is a keyboard trap.** The capture pass makes it easy to write a
container that takes Tab, or Escape, and never gives it back. Nothing in the platform takes a key back
once a handler has stopped its propagation, so the design's only defence is that the pass is opt-in and
named. The developer guide says the rest: a container that captures must have a case in which it
leaves the event alone.

**Ordering changes that look like bugs.** D5 keeps accelerators at the window tier, which preserves the
native ordering; D24 makes a *disabled* item's shortcut fall through to the tree, which is a visible
difference on three platforms at once - a key that an older menu bar swallowed now reaches the focused
control. It is deliberate, and it was released with a note rather than discovered. Moving the tier
itself would be a different change and should be its own pull request with its own note.

**Performance.** A path allocation per key press and per pointer move is the kind of cost this
repository measures - `ProcessMouseMove` runs at pointer rate, and the hover chain is two reusable
lists allocated once per host (`_hoverChain`, `_previousHoverChain`, `UiHost.cs:52-53`) for exactly
that reason. The path is a buffer per host for the same reason: `_inputPaths` (`UiHost.cs:76`) keeps
one `Control[]` per nesting level of the route, a walk fills the buffer of its own level and reuses it
for every event that level sees, and a buffer is only replaced when a path is deeper than that level
has ever been. The levels are what makes the reuse safe. A route is not reentrancy-free - a key or
bubble handler can call `ProcessKeyDown`, `ProcessMouseDown` or `ProcessContextMenu` again - so a
single shared buffer would be rewritten under the outer walk and the rest of that walk would visit the
wrong nodes, silently, and only under a handler that routes. Giving each nesting level its own buffer
is the separation the two hover lists keep between previous and current, extended to as many levels as
handlers actually nest. Measured over 10,000 `ProcessMouseMove` calls with
`GC.GetAllocatedBytesForCurrentThread()`, a move allocates the same number of bytes on an eight-node
path as on a two-node one, and the residual is the event object and the entry point's closure rather
than the path, so the cost no longer grows with the tree. The first event at a depth a level has not
seen, or at a nesting level that has not run yet, does allocate that one buffer; the steady state
allocates nothing. `InputRoutingTests` pins both halves: the move allocation is asserted equal at two
depths (`ARoutedPointerMovesAllocationDoesNotGrowWithThePath`), and a handler that routes a second
event is asserted not to disturb the outer walk
(`ARouteStartedFromAHandlerDoesNotRewriteTheOuterWalksPath`).

Skipping the path when nothing can see the event is harder than a flag on an interface would make it: a
virtual on every control cannot be asked "does anything on this path participate", so the cheap case is
a virtual call whose default body is a null check and a target comparison, and there is no per-subtype
bookkeeping that would restore a strict flag. Adding a counter of subscriptions and overrides to
`Control` to avoid that virtual call is not worth a field; whether it is needed belongs with the
NativeAOT measurement in section 7.

**The synchronous `Guard` boundary.** Every host entry point runs inside `Guard` (`UiHost.cs:3031`), so
an exception in a routing node reaches `Application.AddUnhandledExceptionHandler` rather than unwinding
into the platform's message procedure. A pass is where a user handler's exception lands inside that
boundary; the pass stays inside `Guard`, and a throwing observer aborts the walk for the rest of it -
`Guard` has no per-node recovery, and this layer is where that starts to matter.

**Testing.** A headless scene drives `ProcessKeyDown`/`ProcessMouseDown` and asserts on what each node
saw, which is the right place for the routing rules: `InputRoutingTests`
(`tests/core/Kolvir.Tests/Core/InputRoutingTests.cs`) pins the walk, the two flags, the target-only
dispatch, the inert-subtree cut and the disabled-target rule, the capture pass's two stops, the
nested-route buffer and the move allocation; `InertTests` pins the reachability rules the cut relies
on - hit testing, focus, Tab order and the selection walk - and `ControlModelTests`' Tab-order cases and
`ColorPickerTests`' focus-out case cover the focus behaviour around it.

What a headless test cannot prove is the platform half. These were run on the real hosts in
[TESTING-RUNBOOK.md](TESTING-RUNBOOK.md) - `linux` is Ubuntu 24.04 on X11 with GTK4, `macvm` is macOS
27.2 with AppKit - and what follows is what each one returned rather than what it was supposed to
return:

- **A key claimed on the path stops the composition, and the text after it.**
  - **Windows**: the rule is the platform's own - `IsKeyHandledByUi` returning true skips
    `TranslateMessage` (`Win32ApplicationBackend.cs:588-614`) and `TryHandleKeyDown` cancels a live
    composition when the UI took the key (`Win32WindowBackend.cs:1441-1451`).
  - **macOS: PASS, measured.** With a live Kotoeri composition and a visible candidate window, a
    claimed key reset the mark, cleared the field, and the stale preedit never committed. The control
    run - nothing claiming - left the composition alive and accumulating, so the reset is the claim's
    doing and not the field's. One caveat: on AppKit a plain key is consumed by the input method before
    the tree can claim it, so the claim was made with a Control/Command chord, and the
    `doCommandBySelector` reset with a mark live was not exercised.
  - **GTK4: NOT PERFORMED.** The `linux` host has only xkb engines - nothing on it composes - and no
    composition was faked to stand in for one. Still open.
- **`IsRepeat` says whether a press is a repeat, where the platform has an answer to give.**
  - **Windows: unmeasured.**
  - **macOS: the plumbing is verified, the gesture is not.** A posted `NSEvent` - synthetic, and
    labelled as such - carried `IsARepeat` through both delivery paths, `KeyDown`
    (`AppKitSkiaView.cs:946`) and `doCommandBySelector` (`:1294`). A genuine held key could not be
    produced over SSH.
  - **GTK4: accepted, and not required to be proven.** With X autorepeat enabled the X server repeats
    the key and an XI2 monitor sees the repeats, but a bare `GtkEntry` received **one** character.
    That was measured under XTest injection, which may not be what drives GTK's own repeat, so the
    measurement is weaker than it looks. What follows is stated rather than assumed either way:
    `Gtk4KeyRepeat` synthesises the flag, so `IsRepeat` on GTK4 may be false for a held key at all
    times. That is the platform's convention for typing, the project follows it (3.3), and the entry
    is recorded as a known outcome rather than an open check.
- **Alt+mnemonic reaches the bar on GTK4, where a popover may hold the focus: PASS.** With a text box
  focused, Alt+F opened the menu and the press never reached the tree. A mnemonic that does not exist -
  Alt+Z - does reach the tree, which is the control that shows the tier is claiming only what it owns.
- **A disabled menu item's shortcut reaches the focused control, and reaches nothing when no control
  claims it (D24): PASS on macOS and GTK4.** A disabled item's shortcut was delivered to the focused
  control rather than vanishing. On macOS that holds through both paths, the library's own menu and
  AppKit's menu bar. The behaviour found and confirmed as deliberate: `AppKitKeyMap.ToModifiers` does
  **not** report Command, because "Command is deliberately not reported: it drives the menu bar's key
  equivalents rather than the UI's own Ctrl-style shortcuts, so mapping it onto `Modifiers.Control`
  would fire shortcuts the user did not ask for" (`AppKitKeyMap.cs:122-126`) - so a Cmd shortcut that
  falls through arrives at the tree with no modifier at all, and an application that wants to catch one
  as a `Shortcut` cannot.
- **A pointer capture lost to the system does not deliver a release.** Implemented on all three
  backends at the app's own move handoff (4.1): Win32 `WM_CAPTURECHANGED` plus the drag handoff, AppKit
  before `performWindowDragWithEvent:`, GTK4 by resetting the click gesture after
  `begin_move`/`begin_resize`. **Measured on macOS: PASS** - the gesture survived Cmd+Tab and
  Cmd+Shift+4 and delivered its release outside the window, so app deactivation is *not* a
  capture-lost case and the release really does come back to the app. What remains unmeasured is
  whether any compositor or macOS version actually withholds the release, which is the situation the
  handoff exists for.

Those belong on the real-hardware matrix in [TESTING-RUNBOOK.md](TESTING-RUNBOOK.md). Most of them are
still unproven on at least one host, with one exception: GTK4's repeat is an accepted platform
difference (3.3), not something to chase. A pull request that touches this layer should name the
checks it performed rather than claiming the suite covers it.

## 9. What this document does not decide

Recorded so the next reader does not look for them. The vocabulary is settled - `Handled`,
`DefaultPrevented`, `StopPropagation()`, `PreventDefault()`, `OnInputCapture`, `OnInputBubble`, and
"capture" and "bubble" for the two passes - and so is where a popup's separate tree hangs, which is
D25: it is not on this list.

What is on it:

- **Nothing structural.** `InputEventArgs` is a class, and the path is a buffer on the host, one per
  nesting level; those were the two implementation decisions the design left open, the code answers
  both, and neither answer changes what sections 3 and 4 set out.
- **The wheel's walk, which is settled and is recorded here because the code cites this section for
  it.** The wheel keeps its per-node dispatch: there is no private ancestor walk in `UiHost` any more
  and the wheel travels the shared route, but every node on its bubble pass is still offered its own
  handling. That is a permanent exception rather than a release: dropping it changes what a wheel over
  a label inside a scrolling panel does, which the existing wheel tests catch. D13 carries the
  carve-out and the reason, and it is the one place an ancestor reaches a legacy virtual.
- **The two defects the layer makes expressible, which have not been tidied up.** `TabControl`'s
  `Key.Tab` cases (`TabControl.cs:304`, `:309`) are still unreachable, because the host answers Tab
  before the control sees it, and `ColorPicker`'s popup fields still re-enter the host with
  `Host?.ProcessKeyDown(Key.Tab, Modifiers.None)` (`ColorPicker.cs:1384`, `:1508`) because the model
  gives them no way to ask for the next step. The cases could be deleted and the re-entry replaced by
  what the model provides, and nothing depends on either - the layer is proved by what it makes
  expressible rather than by workarounds it forces someone to remove.
- **One definition of "the ancestors above this control".** `DragDropRouter` keeps its own `HitTest`
  (`DragDropRouter.cs:231`) rather than sharing `RentInputPath`, so a drop and a routed event compute
  the same chain twice. Merging them is a small, self-contained change.

### A tooltip-like popup - recorded, not designed

The ask: a popup should be designatable as **tooltip-like** for both keyboard and mouse. It is here
because it is not decided, and because it touches D25's premise - all of D25 assumes a popup that takes
input. Nothing below designs it. What follows is the current state, because it is uneven and whoever
picks this up would otherwise rediscover all of it.

**The pointer half exists, but not on every backend.**

- `Popup.TakesPresses` is a `bool?` (`Popup.cs:158`), and null follows `DismissOnOutsideClick`
  (`:398`) - so a popup that dismisses on an outside press takes that press.
- Win32 acts on it: `WS_EX_TRANSPARENT` when it is false, with the reason already in the comment - "a
  tooltip must not swallow the press that was meant for the control underneath it"
  (`Win32PopupWindow.cs:274-277`).
- AppKit acts on it: `IgnoresMouseEvents = !_takesPresses` (`AppKitPopupWindow.cs:121`).
- **GTK4 does not.** `_takesPresses` is assigned and exposed and never read - `Gtk4PopupWindow.cs:78`,
  `:97` and `:162` are its only occurrences - so a tooltip on GTK4 would still swallow clicks over its
  own rectangle. What a popover uses to be pick-through is part of what this follow-up has to answer.

**The keyboard and focus half exists nowhere.** `PopupSession.ListenForKey()`
(`PopupSession.cs:196-205`) unconditionally builds a `PopupInputSink`, adds it to the host and calls
`FocusContent()`, which puts the focus into the popup's tree. There is no option to skip it, and
setting the content's `Focusable = false` does not help: `Target()` falls through to the first tab stop
and then to `_content` itself (`PopupInputSink.cs:247-270`).

**The options object cannot express the combination its own interface documents.**
`IPopupService.cs:74-85` states the intent - "A tooltip is dismissed by an outside press but must let
that press reach the control underneath it, so it takes nothing and dismisses" - and
`IPopupWindow.TakesPresses` (`IPopupService.cs:85`) exists to carry it. But `PopupOptions` exposes only
`DismissOnOutsideClick` (`PopupOptions.cs:139`), and that one flag decides both, so `ShowPopupAsync` can
produce "takes nothing and does not dismiss" and nothing else. Only the lower-level `Popup` class can
ask for dismiss-plus-pass-through, by pairing `DismissOnOutsideClick = true` with
`TakesPresses = false`.

**What it means for the routing, and this is the part that touches the ladder.** A popup that takes
neither keys nor presses never takes the focus, so it never becomes a path root: no sink is
registered, `FocusContent()` never runs, and the owner's routing proceeds as though the popup were not
there. D25's rule - the popup's content root is the root of the key path - applies to popups that take
input. That is why D25 carries the clause; a reader who assumed every popup becomes a path root would
build the tooltip case wrong.

**Open questions, for the pull request that does this rather than for this one:** whether one option
covers both halves or two separate ones (a read-only palette may want to take presses and no keys);
whether a tooltip-like popup may ever contain focusable content; what GTK4 uses in place of the Win32
and AppKit mechanisms; and whether `FocusContent()` is skipped outright or replaced by an explicit
"does not take the keyboard" state on the popup.
