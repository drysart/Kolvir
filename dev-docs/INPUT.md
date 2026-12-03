# Input routing - design plan

One chain from the root of the tree to the control an event is aimed at, walked twice - a capture pass,
in which a container may take an event before the control sees it, and a bubble pass, in which the
control handles it and each container may watch or stop it - with a keyboard press and a pointer press
both routed through it.

Status of this document: **a plan, not a record.** All six stages in section 6 are built; the
follow-ups recorded in section 9 - a tooltip-like popup among them - are not. It is written to be
argued with: the recommendation and its reasoning come first, decisions are marked **D***n* and open
questions **Q***n*, and a reader who disagrees with one of them should be able to see exactly which
case it was decided on.

The document covers keyboard and mouse together because they are the same problem - an event with a
target, a path to it, and a decision at each node - and because designing them separately is how a
toolkit ends up with three input mechanisms instead of one.

## 1. The problem

Kolvir routes a key press to exactly one control, and a pointer press to exactly one control. Neither
has a path, so the tree above the target is invisible to the event. Five things follow, all of them
observable in the tree today:

**A parent cannot watch a key without swallowing it.** A `Control.AddKeyDownHandler` handler on a
container never hears about a key one of its children received: the host calls `RaiseKeyDown` on the
focused control and stops there (`UiHost.cs:1784`). The only way to hear about a key from an ancestor
is to take the focus for that ancestor, which changes what the key means.

**A handler cannot observe without consuming.** At the target, `KeyEventArgs.Handled` is one flag
answering two questions: "has this been dealt with, so nothing further should see it" and "should the
control skip its own handling". Nearly every key override in the tree opens by reading it -
`if (e.Handled) return;` (`TextBox.cs:995`, `VirtualList.cs:780`), `if (e.Handled || !EffectiveEnabled)`
(`NumericUpDown.cs:321`, `Expander.cs:474`), `if (!EffectiveEnabled || e.Handled)` (`TabControl.cs:262`) -
because the control's built-in handling
reads the *application's* answer to the second question. So a handler that wants to notice Ctrl+C and
let the text box copy anyway cannot say so; setting the flag to observe cancels the copy, and leaving
it clear tells the platform the key was not consumed.

**A container cannot answer a key its children would otherwise answer first.** `Tab` is the clearest
case, and it is decided by the host rather than by the tree: `ProcessKeyDown` moves the focus on Tab
and returns before the focused control sees it (`UiHost.cs:1778-1782`). `TabControl.OnKeyDown` still
has the two `Key.Tab` cases (`TabControl.cs:304`, `TabControl.cs:309`) that would move its selection -
they are unreachable through the host's entry point. The workaround that exists is a control reaching
back into the host from inside its own key handler:
`Host?.ProcessKeyDown(Key.Tab, Modifiers.None)` in each of the colour picker's popup fields
(`ColorPicker.cs:1384`, `ColorPicker.cs:1508`), with `EnterInTheHexFieldMovesTheFocusOutOfThePicker`
pinning it as intended behaviour. That call is a control asking for a next-step the model does not
have.

**The selection is only reachable by right-click.** A selection spanning several controls belongs to
the host (`Selection`), not to any control on the focus chain, and the only general route to its Copy
is the context menu's fallback (`UiHost.ProcessContextMenu`, `UiHost.cs:1735-1739`), which runs after
the control and the application's handlers have both declined. Ctrl+C over a multi-control selection
works only because `TextBox.CopySelection` calls `Host?.CopySelection()` when its own copy has nothing
to do (`TextBox.cs:506-512`) - the target reaching over its own head to something that is not in the
tree at all, and doing it privately, control by control.

**An accelerator is a menu's, or it does not exist.** A `Shortcut` on a `MenuItem` is dispatched by
`MenuBar.TryInvokeShortcut`, which the host calls before the focused control
(`UiHost.cs:1773`, `Window.cs:581`). A control cannot declare one, and a *disabled* menu item still
claims the key (`MenuBar.cs:54-60`), so a shortcut the user can see greyed out cannot be shadowed by
a nearer, more specific meaning. That is the right default for a global command and the wrong one for
everything else.

None of this is a defect in any one control. It is a missing layer: there is no answer to "who else
gets to see this before and after the target".

## 2. What happens today

### 2.1 A key press

`UiHost.ProcessKeyDown` is the whole of it (`UiHost.cs:1756`), in this order:

| # | Node | What it does | Stops when |
| --- | --- | --- | --- |
| 1 | Input sinks, newest first | `IInputSink.ProcessKeyDown` - an open menu, a popup, an overlay that blocks input | the sink returns true |
| 2 | The window's menu bar | `MenuBarView.ProcessKeyDown`: Alt+mnemonic opens a menu (`MenuBarView.cs:90`) | a menu opens |
| 3 | The window's shortcuts | `Window.TryInvokeShortcut` -> `MenuBar.TryInvokeShortcut`, including submenus, including disabled items (`UiHost.cs:1773`) | any item matches |
| 4 | Focus traversal | `Tab` / `Shift+Tab` walk `TabStop` + `Focusable` controls | always, for Tab |
| 5 | The focused control | `RaiseKeyDown` -> `OnKeyDown`, gated on `EffectiveEnabled` (`Control.cs:3952`) | `e.Handled` |

A reader can predict a key press from that table plus one fact: steps 1-4 are host policy written in
one method, not a property of the tree. The tree does not participate; it is a list of one.

Three consequences worth naming, because the new model has to keep them:

- **Steps 1 and 2 are capture in all but name.** The sink stack exists precisely so that a menu or
  popup can take the keyboard away from the focused control (`IInputSink.cs:5-24`), and
  `MenuBarView.ProcessKeyDown` exists because Alt+F must reach the bar "even when a control has the
  focus". Capture is not a new idea here; it is an idea that lives in one method.
- **The release is routed differently from the press.** `ProcessKeyUp` asks the sinks, remembers
  which sink took a press in `_keysTakenBySinks`, and otherwise calls the *currently* focused control
  (`UiHost.cs:1807-1834`). If the press moved the focus, the release lands somewhere else - which is
  why a `Button` that presses on key-down and clicks on key-up is only correct while the focus stays
  put. That is not on this list as something to fix: **D23** keeps it deliberately, because it is what
  a browser does, and section 3.1 says so out loud.
- **Text is a separate stream and stays that way.** `ProcessTextInput` (`UiHost.cs:1836`) carries
  characters, not keys; composition, dead keys and the IME live entirely in it. The key press only
  reaches it by consequence: returning true from `ProcessKeyDown` keeps `TranslateMessage` from making
  a `WM_CHAR` (`Win32ApplicationBackend.cs:587-609`), and the Win32 backend cancels a live
  composition when the UI consumed a key (`Win32WindowBackend.cs:1440-1451`).

### 2.2 A pointer press

| Event | Target | Path | What can see it |
| --- | --- | --- | --- |
| Move | `_captured ?? hit` (`UiHost.cs:1498`) | none | the target only |
| Press | `hit`; also stored as `_captured` (`UiHost.cs:1516`) | none | the target only |
| Release | `_captured ?? hit`, then cleared (`UiHost.cs:1574`) | none | the target only |
| Wheel | `_captured ?? hit` | **walked to the root** (`UiHost.cs:1684-1694`) | the target and every ancestor until one sets `Handled` |
| Enter / Leave | the hover chain | **walked to the root** for ancestors that opt in (`HoverIncludesChildren`, `UiHost.cs:1625-1655`) | the hovered control and the ancestors that asked |
| Context menu | `hit` | **walked to the root**, then the host, then the selection | the control, its nearest ancestor with a handler, the host's handlers, the selection's Copy |

`MouseEventArgs.Handled` says in its own documentation that for everything but the wheel the flag is
"a convention between a handler and its control, which is free to ignore it" (`EventArgs.cs:66-75`).
That is the shape of the gap: the wheel and the context menu already bubble, the wheel's bubble is
what makes a scrollbar inside a panel work, and the other pointer events have no path to walk.

The context menu is the model to generalise. `UiHost.ProcessContextMenu` asks the control, falls back
to the host's handlers, and offers the selection's Copy last (`UiHost.cs:1720-1750`), with
`Control.RaiseContextMenuOpening` walking to the nearest ancestor that has a handler
(`Control.cs:613-624`). Control, then application, then the host-level aggregate: that is the
ordering this document proposes for every event, and it already works.

## 3. The proposed model

### 3.1 One path, two passes

Every routed event is aimed at one **target**, and the **path** is that target and its ancestors, root
first. Outside the path sit the tiers that are not controls - the host's and the window's - and each
of them appears on both sides of it. The whole dispatch, outermost first, reads:

```
input sinks                 newest first: an open menu, a popup, an input blocker
  Host, capture             the input that manages the selection
    Window, capture         Alt+mnemonic, the menu accelerators, focus traversal
      capture pass          root -> target, inclusive; opt-in; may stop propagation
      bubble pass           target -> root; the target's own handling is dispatched here
    Window, bubble          window-level defaults for what the tree declined
  Host, bubble              the commands that consume the selection
```

Both tiers carry the two pass names, because a tier sits on both sides of the path and the pass is
what reaches it: `Host, capture` and `Window, capture` are seen on the way in, `Window, bubble` and
`Host, bubble` on the way out. One vocabulary, used for a position as well as a direction.

A popup's tree is a second path rather than a second ladder: it hangs **inside the host tiers and
ahead of the window tiers**, so the owner's `Host, capture` and `Host, bubble` wrap it and its own host
supplies the two positions just inside them. D25, at the end of 3.4, is the whole of that.

"Capture" is also `CaptureMouse`, and this document spells that one **pointer** capture everywhere it
could be confused - the pointer's capture overrides the target, not the phase. The DOM has the same
overlap between its capture phase and `setPointerCapture`, so this is a known collision rather than a
second mechanism.

- The **capture pass** walks root -> the target, inclusive. A node that calls `StopPropagation()` ends
  the dispatch: the rest of the path is not asked and the target's own handling does not run. This is
  where Alt+F beats a text box, and where a modal dialog keeps keys from escaping.
- The **bubble** pass walks target -> root, and the target's own handling happens inside it. At the
  target the node raises its bubble handlers and then dispatches the legacy virtual - `OnKeyDown` for
  a press, `OnKeyUp` for a release, and the pointer pair for a pointer press and release - which is
  what the default body of `OnInputBubble` is for (3.3). The same call stops the rest of the bubble.
  This is where a panel watches Ctrl+S, and where a split container notices a key its divider child
  did not want. The wheel is the one event whose own handling is dispatched at every node on the pass
  rather than at the target, because the containers above the pointer are what act on a turn; D13
  carries that carve-out and the reason it exists.
- **Two passes, not three.** The target is a node of both, which is the DOM's own shape: a listener on
  the target runs in the capture phase and again in the bubble phase. What the DOM calls the default
  action is, here, the legacy virtual that `OnInputBubble`'s default body dispatches at the target, so
  there is still no third stage. `InputEventArgs.IsCapturing` is what tells a node which visit it is
  in, and it is the property that keeps the two visits from being confusing.
- The target's own handling is skipped when propagation was stopped in the capture pass, or when the
  default was prevented. The first of those is now reachable from the target itself: a control that
  calls `StopPropagation()` in its own `OnInputCapture` never reaches its `OnKeyDown`. That is a state
  worth naming rather than a hazard - it is how a focused control says "nothing in here acts on this
  key" - and it is why stopping propagation at the target is not softened into the bubble.

**D23. The release follows the DOM: focus for keys, pointer capture for pointers.** The DOM keeps no
memory of the path a press travelled. `keyup` is dispatched to the element that has the focus *now*,
whatever was focused when the key went down, and `pointerup` goes to the element holding pointer
capture. Kolvir follows both:

- a key release is aimed at the currently focused control, which is exactly what `ProcessKeyUp` does
  today (`UiHost.cs:1807`);
- a pointer release is aimed at `CapturedControl ?? HitTest(location)` (4.2), and the host already sets
  capture on every press (`UiHost.cs:1516`), so in practice at the control the press landed on. The
  focus plays no part in it: the target is the hit test, or the capture that overrides the hit test.

The candidate Q4 put first - remembering the path a press travelled, the way `_keysTakenBySinks`
remembers which sink took which key - is **not** adopted, because it is not what a browser does. It
also carried a question of its own, what a remembered path means for a node that has since been
removed, disabled or hidden; not remembering removes the question.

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
pointer rule in terms of focus would break the drag case above. Both rules belong in the developer
guide next to the repeat rule in D22. The sink memory stays as it is: a sink sits above the tree rather
than on the path, and `_keysTakenBySinks` answers "which popup took this key", not "which controls saw
it".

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
(`TextBox.cs:995`) and once by the host (`UiHost.cs:1784`) - and collapsing them is what makes every
observer a swallower.

**D2. `Handled` keeps its name - the one place this is not the DOM's - and its old meaning at the
target implies the second.** The DOM spells the two as `stopPropagation()` and
`defaultPrevented`, a method and a property, and has no readable property for "propagation was
stopped": `cancelBubble` is a legacy, half-write-only leftover. `Handled` fills that role here, every
control's key override already reads it, and keeping it is a decision rather than an oversight.
The implication is permanent rather than a step on the way somewhere: an installed application handler
that sets `Handled` expects the control's built-in path to be skipped, and a release that quietly
stopped skipping it would make text boxes insert characters the application had filtered out.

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

**D21. A key claimed in the capture pass stops the text and the composition that would have followed
it, and `Handled` is the flag that stops them.** Returning true from `ProcessKeyDown` today prevents
`WM_CHAR` (`Win32ApplicationBackend.cs:587-609`) and cancels a live IME composition
(`Win32WindowBackend.cs:1440-1451`), so the capture pass inherits a meaning on Windows instead of
adding one. No third state is needed: a handler that only watches leaves `Handled` clear, and one that
skips the target's own handling without claiming the key calls `PreventDefault()`. The rule is
therefore that **the characters and the composition follow `Handled`, not `DefaultPrevented`** - a key
the tree claimed produces no text, and a key the tree declined to act on but did not claim still
produces its text.

Windows is the only platform where that is verified. **What AppKit and GTK4 do with a key consumed
before the input method sees it is not established here, and must be measured rather than assumed**:
an IME that keeps composing after a claimed key leaves exactly the half-typed state this decision
exists to prevent. Those two checks are on the real-hardware matrix in section 8, and the feature is
not done until they answer; if a backend turns out to differ, the backend is what changes, because one
column of the matrix saying "cancelled" and another saying "still composing" is not a design.

### 3.3 The two axes, in code

The shape only - no implementation:

```csharp
namespace Kolvir;

/// <summary>One routed input event: a key, a pointer press, a pointer move.</summary>
public class InputEventArgs
{
    /// <summary>
    /// The control the event was aimed at. The default bubble body dispatches the legacy virtual
    /// when this is the node it is running on, so this is what makes the target's own handling
    /// happen inside the bubble pass rather than in a phase of its own.
    /// </summary>
    public Control? Target { get; internal set; }

    /// <summary>True during the capture pass, false during the bubble pass - so a node that is the
    /// target can tell its two visits apart.</summary>
    public bool IsCapturing { get; internal set; }

    /// <summary>No further node is asked. What <see cref="StopPropagation"/> sets.</summary>
    public bool Handled { get; set; }

    /// <summary>The target's own handling is skipped. The DOM's defaultPrevented.</summary>
    public bool DefaultPrevented { get; set; }

    /// <summary>No further node is asked.</summary>
    public void StopPropagation() => Handled = true;

    /// <summary>The target's own handling is skipped; the walk carries on.</summary>
    public void PreventDefault() => DefaultPrevented = true;

    /// <summary>
    /// Which half of a keystroke this is, so the default bubble body knows which legacy virtual to
    /// dispatch at the target.
    /// </summary>
    internal InputEventKind Kind { get; set; }
}

/// <summary>Which legacy input virtual an event reaches at the target.</summary>
internal enum InputEventKind
{
    /// <summary>A kind the bubble body does not dispatch; the default value.</summary>
    None = 0,
    KeyPress,
    KeyRelease,
}

// in Control - the same convention as every other event on Control, whose
// OnClick is `protected virtual void OnClick() => _click?.Invoke(this);` (Control.cs:4138)
public class Control
{
    // ... the rest of Control ...

    private Action<object, InputEventArgs>? _inputCapture;
    private Action<object, InputEventArgs>? _inputBubble;

    /// <summary>
    /// Capture pass: root to the target, inclusive. The target sees the event here before its own
    /// handling runs, then again on the bubble pass. Stopping propagation ends the dispatch.
    /// </summary>
    protected virtual void OnInputCapture(InputEventArgs e) => _inputCapture?.Invoke(this, e);

    /// <summary>
    /// Bubble pass: target to root. At the target, the legacy virtual is dispatched from here,
    /// after the bubble handlers, so an override that does not call base suppresses it - the same
    /// rule every other virtual on this class follows.
    /// </summary>
    protected virtual void OnInputBubble(InputEventArgs e)
    {
        _inputBubble?.Invoke(this, e);

        if (e.Target != this) return;

        // The legacy shape: a handler that set Handled means "skip the control's own handling",
        // which at the target is DefaultPrevented (D2).
        if (e.Handled) e.PreventDefault();
        if (e.DefaultPrevented) return;

        if (e is not KeyEventArgs key) return;

        // Raise*, not On*: the gate lives there. The pointer pair follows for a pointer press and
        // a release once those are routed (stage 5).
        switch (e.Kind)
        {
            case InputEventKind.KeyPress: RaiseKeyDown(key); break;
            case InputEventKind.KeyRelease: RaiseKeyUp(key); break;
        }
    }

    public IDisposable AddInputCaptureHandler(Action<object, InputEventArgs> handler);
    public void RemoveInputCaptureHandler(Action<object, InputEventArgs> handler);
    public IDisposable AddInputBubbleHandler(Action<object, InputEventArgs> handler);
    public void RemoveInputBubbleHandler(Action<object, InputEventArgs> handler);
}
```

`Target` and `IsCapturing` are `internal set` rather than the `{ get; }` this sketch first carried:
the code that builds the route is what stamps them, and an internal setter keeps both properties
read-only outside the assembly, so no public constructor parameter or setter had to appear for the
router's sake. `Kind` is the same kind of internal detail, and it exists because the args otherwise
carry nothing that tells a press from a release: both are a `KeyEventArgs`, and the default body has to
choose between `RaiseKeyDown` and `RaiseKeyUp`. `None` is the zero value so that args nobody stamped
with a kind dispatch nothing rather than silently reading as a press; stage 5 adds the pointer kinds
to the same enum.

`KeyEventArgs` and `MouseEventArgs` derive from `InputEventArgs` and keep their own payload: `Key`,
`Modifiers`, `Location`, `Button`, `ClickCount`, `Delta`. Their existing `Handled` becomes the
inherited one - the same property, with one meaning instead of two. `KeyEventArgs` also gains
`IsRepeat` (**D22**).

Five rules are readable from that body, and each of them is why the dispatch belongs there:

**The body dispatches with `Raise*`, not with `On*`, because `Raise*` is the entry point that applies
the `EffectiveEnabled` gate.** Every member of that family has the same shape - `RaiseKeyDown`
(`Control.cs:3952`), `RaiseMouseDown` (`:3875`), `RaiseMouseUp` (`:3883`), `RaiseMouseMove` (`:3891`),
`RaiseMouseWheel` (`:3900`) - and each one runs its `On*` only while the control is effectively
enabled. A default body that called `OnKeyDown` directly would let a disabled control act on input,
which is a behavioural difference and not a naming preference. The rule that follows is worth stating
once, because it is the kind of thing an implementer gets wrong once: **`Raise*` dispatches and `On*`
is overridden.** The default bubble body is a dispatcher, so it belongs on the `Raise*` side, and a
control that overrides `OnInputBubble` and wants its own handling reached should reach it the same way.

**The args are the channel, and the family returns `void`.** The members are not uniform today:
`RaiseKeyDown` (`Control.cs:3952`), `RaiseKeyUp` (`:3963`) and `RaiseMouseWheel` (`:3900`) return
`bool` (`e.Handled`), while `RaiseMouseDown` (`:3875`), `RaiseMouseUp` (`:3883`), `RaiseMouseMove`
(`:3891`) and `RaiseTextInput` (`:3973`) return `void`. The inconsistency is removed rather than lived
with, and the direction is `void`: the args carry the outcome, the default bubble body already reads
`Handled` and `DefaultPrevented` off them, and a `bool` beside them is a second channel that can only
disagree with the first. Four of those seven already work that way, so this is the shape that needs no
justification and the three `bool`s are the ones to change.

**That change is free, which is why it is a decision rather than a preference.** Every member of the
family is `internal` and non-virtual, so a return type is not public surface and no override anywhere
names it - the edit is the declaration and its call sites and nothing else. The call sites that read
the value are five, all internal, and all become flag reads on the args:

- `UiHost.cs:1686` - the wheel's private ancestor walk, which stops at the first control whose call
  returned true. It reads `e.Handled` after the call instead.
- `UiHost.cs:1795` - the focused control's press, `== true` today.
- `MenuView.cs:784` - `ForwardToHostedControl`, which returns the claim out of a menu's
  `ProcessKeyDown`; it reads `e.Handled` and returns that.
- `PopupInputSink.cs:105` and `:141` - the popup's press and release, `== true` today.

There is a sixth call into the family and it already discards the result: `UiHost.cs:1869` calls
`RaiseKeyUp` for its effect and ignores the `bool`. That is the argument in miniature - the release
side never needed the value, and the press side only needs it until it reads `Handled` instead.

**The order inside the node is the order `KeyEventArgs.Handled` already documents.** A control runs its
handlers first and skips its own handling when the flag is set (`EventArgs.cs:98-100`), so the bubble
handlers on the target run before its built-in handling and can suppress it - one body, one order, and
not a new one arrived at by accident.

**Only the target dispatches the legacy virtual, and that is now structural.** The `e.Target != this`
test is the whole of D13: an ancestor is on the bubble pass, runs its handlers, and returns, so
`OnKeyDown` cannot fire anywhere but at the node the event was aimed at. No rule has to be remembered
and none can be broken by a later edit to the walk. The wheel is the single exception, and it is a
carve-out on that test rather than an opening in it: `e.Kind != InputEventKind.PointerWheel` lets the
wheel dispatch its own handling on an ancestor's visit too, because a turn is what a container acts
on for the control it holds. D13 states why that shape is preserved, and the body in `Control.cs`
names the gate.

**An override that does not call `base.OnInputBubble(e)` suppresses the control's own handling.** This
is the house convention rather than an exception - the virtual is the raiser, `OnClick`'s shape
(`Control.cs:4138`), and an override that skips `base` hides the subscribers - but it is the one sharp
edge the shape introduces: a control that overrides `OnInputBubble` and forgets the call stops
receiving `OnKeyDown` whenever it is the target. It belongs in the developer guide beside the existing
rule about handlers and overrides.

**D22. Repeats travel the chain, and `KeyEventArgs` grows `IsRepeat`.** Windows sends a repeated
`WM_KEYDOWN` for a held key and the host routes every one identically, so the routing layer already
delivers a held key as a stream and cannot tell a repeat from a fresh press - which leaves every
capture handler to dedupe by hand. Adding the flag does not change the stream; it moves the *decision*
to the control, where it belongs: a control that acts on press decides whether a repeat is another
press, and `Button` - which presses on key-down and clicks on key-up, so a repeat is a press with no
click - can now say so on purpose instead of relying on that being right by accident.

Where the flag comes from is per platform, and none of it is derived in the routing layer:

- **Windows**: bit 30 of the `WM_KEYDOWN`/`WM_SYSKEYDOWN` `lParam`, the previous-key-state bit. The
  message is already in hand where it is needed - `IsKeyHandledByUi` takes `in NativeMethods.MSG`
  (`Win32ApplicationBackend.cs:591`), so `message.lParam` is right there - and the only thing missing is
  that `:608` forwards `message.wParam` alone. So the work is one read at that line and two signatures
  below it: `TryHandleKeyDown(IntPtr wParam)` (`Win32WindowBackend.cs:1436`, which has no other caller)
  and the `_host.ProcessKeyDown(key, modifiers)` it makes (`:1440`). That is not plumbing `lParam` into a
  layer that cannot see it; it is a bit already in reach, because `TryHandleKeyDown` is the only path a
  physical Windows key press takes to the host.
- **AppKit**: `NSEvent.IsARepeat` on the event being handled (`AppKitSkiaView.cs:880-943`).
- **GTK4**: the `GtkEventControllerKey` key-pressed signal carries keyval, keycode and state, and this
  document found no repeat flag among them (`Gtk4PopupWindow.cs:353-370` is the shape). There is none
  to read, so the flag is **synthesised**: a press whose keyval, keycode and modifier state match the
  key currently held - tracked from `key-pressed` and cleared by `key-released` - is the repeat, and
  every press of that key up to its release after the first answers true. Stage 3 built that as
  `Gtk4KeyRepeat`, one per view, because the two GTK4 key surfaces (the window's view and a popup's
  popover) have separate key controllers and never share a stream. That is a platform gap written
  down, not one papered over with a plausible-looking `false`, and it is why GTK4 is the one backend
  whose repeat flag is a guess rather than a reading.

The flag travels on the host's `ProcessKeyDown`, so it is not a Win32 concern even though Windows is
where it is easiest to source. That signature has six call sites in the backends: one in Win32
(`Win32WindowBackend.cs:1440`), three in AppKit (`AppKitApplicationBackend.cs:594` feeding the editing
accelerators back in, `AppKitSkiaView.cs:943` the physical `KeyDown`, `:1248` the
`doCommandBySelector` forwarding, which still holds `_eventBeingInterpreted`) and two in GTK4
(`Gtk4SkiaView.cs:1195`, `Gtk4PopupWindow.cs:359`). Only the accelerator feed is synthesized and
cannot be a repeat; the other five are physical presses and can.

**Where the property lives.** On `KeyEventArgs` (`Core/EventArgs.cs:80`), the plain class that already
carries `Key`, `Modifiers` and `Handled`. It is constructed in five places - three for a press
(`MenuView.cs:784`, `PopupInputSink.cs:105`, `UiHost.cs:1795`) and two for a release
(`PopupInputSink.cs:141`, `UiHost.cs:1869`) - so it takes an optional third constructor parameter
defaulting to `false`. The three press sites pass the flag through and both release sites keep their
current one-line construction, because a key-up has no repeat. The reader should not have to choose
between a property on the args and a parameter on the host: it is both, and the host's parameter is
what carries the value to the property.

**The sinks have to see it too, or the first tier is the one that cannot.** `UiHost.ProcessKeyDown`
asks the sinks before anything else (`UiHost.cs:1769`, through `FindSinkForKeyDown` and the
`IInputSink.ProcessKeyDown(Key, Modifiers, bool)` declaration at `Core/IInputSink.cs:35`), and a sink
never sees a `KeyEventArgs` - it gets raw key and modifiers, and now the repeat flag beside them.
Sinks already receive repeats today, because
every repeated `WM_KEYDOWN` is dispatched identically, so leaving the flag out does not keep repeats
away from them; it only stops them from telling, which would make "repeats travel the chain" false for
exactly the branch that runs first. The case that makes this concrete is **holding Escape while a menu
is open**: the sink takes the press and closes the menu, the sink is gone by the time the key repeats,
and the repeats land on whatever is behind it. A receiver that can see `IsRepeat` on a key whose press
it never saw can ignore the stream; without the flag it walks Escape or Backspace through a control
nobody pressed it in. So the parameter goes on the interface and its three implementations
(`Overlay.cs:100`, `MenuView.cs:492`, `PopupInputSink.cs:68`), and on `MenuBarView.cs:90` as well - not
a sink, but the other receiver on the pre-tree path.

Two smaller consequences follow. The synthesized presses pass `false`: `ColorPicker.cs:1384` and
`:1508` re-enter the host with `Host?.ProcessKeyDown(Key.Tab, Modifiers.None)`, and nothing synthesizes
a repeat. And `MenuView.cs:784` is the opposite case - it raises the event on the focused menu item from
a press the sink was handed - so it forwards the flag rather than dropping it.

The consequence for the model is small and worth naming: repeats are ordinary routed events in both
passes, so a capture handler that ignores them and one that acts on them are both single expressions,
and the three-platform check - hold a key in a text field and in a capture handler, on Windows, macOS
and GTK4 - belongs on the matrix in section 8.

**The virtual is the raiser, and the two participation routes compose rather than compete.** The
default body of each virtual raises the handlers added with its `Add...Handler` pair - `OnClick`'s
shape exactly - so `base.OnInputCapture(e)` forwards to subscribers, and an override that never calls
it suppresses them for that control. `OnInputBubble`'s default body does one thing more: at the target
it dispatches the legacy virtual (3.3), so an override that skips `base` suppresses that as well. That
is the rule a subclass author has to know, and it is the rule that decides what "hooked up to" means:
a handler is added *alongside* the virtual's behaviour, not instead of it. A `TabControl` that
overrides `OnInputBubble` to mirror its selection and an application that subscribes a handler to the
same control both run, the override deciding whether the subscribers run inside it. Neither can silently displace the other, and neither has to discover the
other's existence to avoid fighting over the event.

**D3. (Superseded by D20.) Participation is an interface, not a virtual on `Control`.** Two reasons,
and the second is the one that matters here. The first is that the capture pass is rare by design
(D4), so the code is retained only by the types that implement it, which is what
[FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) section 5.5 asks for ("use an interface the control
implements, never a virtual on the base class").
The second is the hazard: a new virtual on `Control` that every ancestor would receive is a
behaviour change to every existing `OnKeyDown` override at once - `TabControl`'s Left/Right cases
would start running when a *child* has the focus, moving a selection the user did not touch. An
interface that nothing implements changes nothing until a control opts in, which is the argument that
decided it.

D3 is kept above because the argument is part of the record. Its second reason is wrong and is
corrected in the next paragraph; its first - the cost - is right, and D20 pays it knowingly.

**The `TabControl` hazard belongs to a mechanism this design does not use.** Routing `OnKeyDown` up
the tree would indeed make `TabControl`'s Left/Right cases fire from a control that was never meant
to see the event. Routing `OnInputCapture` and `OnInputBubble` up the tree does not: the focused
control still receives `OnKeyDown`, and only the focused control does. Ancestors see the event solely
through the new virtuals, which no existing control overrides and whose default bodies raise a null
delegate - so the first release changes the behaviour of no control that exists today. The correction
is stated rather than the argument deleted, because a reader who found D3 gone would reasonably
assume the hazard it described had also gone.

**D20. Participation is a virtual on `Control` and a handler pair, the convention every other event on
`Control` already uses.** The shape is in 3.3. A subclass that wants the event overrides the virtual;
application code that wants to watch a control subscribes with `AddInputCaptureHandler` or
`AddInputBubbleHandler` and disposes the token. That split is what makes Q6 answerable in both the
subclass case and the application case, and the disposable token is what makes "capture for the
lifetime of one gesture" a `using`
scope rather than a second container - the case D3's interface could not answer at all, because a
type either implements it or does not.

The precedent D3 weighed is on the record: [SELECTION-PLAN.md](SELECTION-PLAN.md) chose virtuals on
`Control` "to avoid casts and interface dispatch, and be AOT friendly", and that was right there
because every selectable control implements the contract. D3 read the difference - very few controls
participate in routing - as an argument for an interface. It is an argument for keeping the default
bodies empty, which D4 already requires, not for a second mechanism. D3 closed by calling a single
virtual "a legitimate fallback - but a decision to take deliberately, with a measured NativeAOT delta,
not by default". That decision has now been taken deliberately, and the measurement is still owed.
Section 7 reports the cost and why the feature-cost policy does not govern this member.

### 3.4 Where the window and the host sit

Above the root, and distinct from it. The window's menu bar is a control that the host holds directly
(`UiHost.cs:648-652`) and hit-tests separately from `Root` (`UiHost.cs:2200`); a window shortcut is
not a control at all; the selection is a host object, not a node. So the path is root -> target, and
the host and the window are two tiers above it. Each of them sits on both sides of the path, so the
tier list has six rows and each tier appears twice. The DOM's `document` has exactly that shape:
capture listeners on it run before any element, bubble listeners run after all of them.

Two decisions (D17, D18) are taken here rather than in section 6, because they are about where a tier
sits and what it may claim rather than about the order in which the layer is built. D25 at the end of
the section answers where a popup's separate tree hangs on this ladder.

| Tier | Runs | What lives there | Why there |
| --- | --- | --- | --- |
| Input sinks | before everything | `IInputSink`: open menus, popups, input blockers | A stack, not a tree. A popup's tree is a different root, and D25 makes this row say *whose* key it is rather than deliver it; the popup's path itself sits inside the host tiers and ahead of the window's |
| `Host, capture` | outermost tier, before the path | the input that **manages** the selection (**D17**) | The host's entry point is what the platform calls, and it is where a press that begins, extends or clears a selection is decided |
| `Window, capture` | next, still before the path | Alt+mnemonic; menu accelerators (**D5**); focus traversal (**D4**) | Native platforms answer these before the focused view, and on macOS they cannot be made to answer later. Tab has to answer here for the same reason: `TabControl`'s `Key.Tab` cases are dead precisely because the host answers Tab before the tree, and moving focus traversal after the tree would wake them up |
| Path | capture down, bubble up | controls; the target's own handling runs inside the bubble pass | The subject of the document |
| `Window, bubble` | after the path | window-level defaults for anything the tree declined - nothing today | Window-level defaults, after the tree has had its turn |
| `Host, bubble` | last | the commands that **consume** the selection (**D17**, **D18**); the application-wide handlers | A focused control may own these for its own caret, so the aggregate waits until it has |

**D4. The capture pass is opt-in, rare, and has three named owners.** Alt+mnemonic, modal scope, and
focus traversal. A default body that claimed anything, or an interface with a useful default
implementation, would let everything eventually grab a key in the pass: the panel that wants the
arrow keys "so scrolling works" because handling them on the child was more work, the form that
wants Enter, the container that wants Escape.
The evidence is in the tree already: `Tab` is answered by the host for focus traversal, so
`TabControl`'s answer to Tab is dead code. Overriding a capture virtual, or subscribing a handler to
one, must stay a declaration a container or an application makes on purpose.

**D5. Accelerators are window-tier capture, not a late default action.** The DOM's ordering would put
them last: a text box that handles Ctrl+S wins, and the accelerator is the browser's default when
nothing did. That is a defensible design, and it is not available here, for a platform reason:
AppKit dispatches a menu item's key equivalent before the view ever sees the key
(`Shortcut.cs:9-22`), and the backend's answer is to feed the editing accelerators *back* into the
host with a synthesized `Modifiers.Control` (`AppKitApplicationBackend.cs:588-597`). An accelerator
that ran last on Windows and Linux would run first on macOS, so the same application would have two
behaviours. Keeping accelerators in the capture pass matches every native platform and keeps one
story. What it does not decide is whether a *disabled* item still claims the key - that is D24.

**D24. A disabled menu item does not claim its shortcut, and the key carries on down the chain.** This
reverses the rationale the tree records today - "a greyed-out command must not silently do something
else" - and the reversal is recorded rather than swapped in quietly, because the old argument was
sincere. Three reasons replace it. First, the DOM has no accelerator space for a disabled command: a
disabled element leaves the tab order and its handlers do not run, so nothing in the model being
followed says a command that cannot act still owns a key. Second, a disabled item that swallows a key
is the "every observer is a swallower" problem D1 fixes, one layer up and in menu form - the key
vanishes with no flag set anywhere the tree can see it. Third, the case the old rationale protected, an
application that wants a key *blocked* rather than *handled*, is what `PreventDefault()` is for, said
deliberately by a control or handler that means it and readable by whoever debugs it next.

What happens to the key is what Q5 called the second option: `MenuBar.TryInvokeShortcut` answers "not
mine" (`MenuBar.cs:54-60` is the claim today), and the key continues down the chain from
`Window, capture` into the tree exactly as if the shortcut did not exist. If nothing in the tree claims
it, nothing happens - the same outcome the disabled command produced before, without the key
disappearing on its way there. The change is small and its meaning is not: a shortcut stops being a key
that only the menu bar may answer, and becomes a window-tier claimant that loses to nothing but its own
disabled state.

**D6. The selection is the host's, and it is reached last for the commands that consume it.** A
selection spanning controls is scope, not an element - the nearest thing this toolkit has to
`document.getSelection()`. Consuming it - Copy, Select All - belongs where the context menu already
puts it: after the control, after the application's handlers, at `Host, bubble`, because a focused
control may have a caret of its own and a text box is allowed to copy that. Pressing Ctrl+C over a
three-control selection reaches the host through the bubble having been declined by everything nearer,
which is exactly the ordering the fallback in `TextBox.CopySelection` (`TextBox.cs:506-512`) hand-codes
today. Reaching it *last for commands* is not the same as *last for everything*: the input that
manages the selection is claimed first, at `Host, capture`, and that is D17.

**D17. The host is a tier with two sides - `Host, capture` and `Host, bubble` - and its capture side is
narrowed to the input that manages the selection.** With no selection, the host has nothing to say and
both sides pass straight through. With one, the two halves of the job land on opposite ends of the
path:

- **`Host, capture`: managing the selection.** The pointer presses, moves and releases that begin,
  extend, clear or drag it, and the keys that destroy it. This is the user's instinct and it is right:
  while a selection exists, the selection is what a press *means*, so a control must not be able to
  swallow the press that was going to extend or clear it. It is also what the code already does for one
  event - `ProcessMouseDown` decides whether a press starts a selection and starts the drag *before*
  the control under the pointer is told about the press (`UiHost.cs:1519-1555`) - which is
  `Host, capture` doing its job; this document states it as a rule rather than leaving it as an
  artefact of where the call happens to sit (Q10).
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

That the host is outermost is faithful to the code rather than a claim of seniority: the host's entry
point is the method the platform calls, and the window's menu bar is a control the host consults
(`UiHost.cs:1756-1775`, which gives the same reason for the window tier's position - "a shortcut is
not shadowed by whichever control happens to have the focus"). What keeps the nesting from *mattering*
is the closed set: on macOS AppKit already answers a menu key equivalent before the process sees it, so
a selection there can never shadow Cmd+F, and the closed set is what makes the same true on Windows
and Linux. The order alone would be a behavioural difference between backends; the order plus the set
is one rule everywhere.

The consequence for a selection that is active when a menu shortcut fires is the case that looks like
a conflict and is not: the key is outside the host's set, so it reaches the menu and the selection is
neither managed nor disturbed by it. A selection stays painted and intact while a menu is open, and a
menu item that consumes it consumes it the way the keyboard would - on macOS the Edit menu's Copy is
literally Ctrl+C handed back to the host (`AppKitApplicationBackend.cs:588-597`), so it arrives at
`Host, bubble` through the same chain, under the same ownership rule, and no application hears a
different answer than it would from the key.

**D18. Ownership decides which side of the host a command lands on: a selection confined to one control
belongs to that control, and one spanning controls belongs to the host.** This rule is what
`Host, bubble` applies, and it is what makes D17's split safe in the two cases a user hits on the
first day. With the caret inside one text box, the box owns Copy and `Host, bubble` is never reached -
the identity the user expects, and what `TextBox.CopySelection` relies on. With a selection spanning a
label and two text boxes, no single control owns the whole, so the host does.

The rule has a consequence the implementation must honour, and the code does not honour it today: **a
control may claim a consuming command only when it actually performed it.** `TextBox.OnKeyDown` sets
`e.Handled = true` for Ctrl+C whether or not `Copy()` found anything (`TextBox.cs:1098-1101`), so a
text box inside a multi-control selection stops the bubble and the aggregate never hears the key.
Under this rule the line becomes a claim on success - `e.Handled = Copy()` - and the aggregate becomes
reachable from the keyboard, which is the point of the whole arrangement. Stated as a proposed rule to
settle in the implementation, not as a measured fact: "the aggregate wins" and "the focused control
wins" are both wrong in a case the user will hit on the first day, and only ownership tells them
apart.

**D25. A popup's tree is a path on the window's ladder - inside the host tiers and ahead of the
window tiers - and a press into it is the window's to route, not the popup's host alone.** This is the
whole of Q9, both halves.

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

**The sink row names the owner; it does not deliver.** That distinction is a change, not a
restatement. Today `PopupInputSink.ProcessKeyDown` calls `Target()?.RaiseKeyDown(...)` itself
(`PopupInputSink.cs:105`) from inside the sink walk at `UiHost.cs:1769`, so a popup key is delivered
into the popup's tree before any owner tier runs - which is exactly the order D25 moves. Under D25 the
sink answers *whose* key this is and the host then delivers it down the popup's path drawn below. An
implementation that keeps the immediate `RaiseKeyDown` silently gets today's order back while the
document says otherwise, so that is the line to check first. What the sink decides today besides
ownership - Escape belongs to the popup whether it closes on it or not, Tab cycles the popup's tree,
and an outer popup declines while a nested one is up (`PopupInputSink.cs:60-118`) - is popup policy
rather than transport: it may stay at the naming step or move into the popup's own path, but it must
not become a second delivery route.

Two constraints decide that position, and they have to be satisfied at once. **Ahead of the window
tiers**, because a key the popup takes must not be seen by the menu bar or an accelerator: a key the
popup's focused control declines is answered false rather than swallowed "so that the platform still
turns it into typed text", and only such a key "still reaches the window's menu bar and shortcuts"
(`PopupInputSink.cs:21-36`, and the release behaves the same). Writing the popup into the `Path` row
instead would let Alt+F beat a text field inside a popup - a silent behaviour change in the wrong
direction. **Inside the host tiers**, because that is the user's answer to the pointer half: the
owner's capture side sees a press that landed in a popup's tree, so a window-level capture handler
intercepts a popup it did not open. The sink is still the row that says whose key this is; it is no
longer the whole of the popup's position on the ladder, and it is no longer where delivery happens.

**Two hosts, so the tier list has to say which tiers run.** A popup has its own `UiHost` -
`Win32PopupWindow.cs:53`, `AppKitPopupWindow.cs:46`, `Gtk4PopupWindow.cs:72` each construct one, and
the Win32 one takes only the services from the window's host (`:263`). So the ladder above has two
`Host, capture` and two `Host, bubble` positions, and the rule is that the **owner's wrap the popup's
path** while the **popup's own sit inside it**: the popup's capture side manages the popup's selection
at the moment the press arrives, and its bubble side is where the popup's own consuming commands are
reached - the duties `PopupDismissCatcher` and a `TextBox` inside a popup both need. Application-wide
handlers stay with the owner: a control inside a popup is an implementation detail of the popup, and an
application that subscribed to its own host should not hear about it twice.

**The pointer half is a change, and this is what changes.** Today a press in a popup's tree is handled
wholly by the popup's own host: `Win32PopupWindow.cs:577` and `:582` are the popup host's
`ProcessMouseDown`/`ProcessMouseUp`, and they are reached from the popup's own window procedure, so the
owner's tiers never see the press at all. That is the hole Q9 describes. Under D25 the owner's
`Host, capture` and `Host, bubble` wrap it: a window-level capture handler sees the press, the owner's
capture side runs on a press that starts inside a popup, and `Host, bubble`'s Copy can reach a
selection that lives behind the popup. What stays the popup's is what belongs to the popup - its own
host tiers, for its own selection, and its tree's own path.

**The owner's capture side runs on that press and leaves the selection alone.** This is the one place
D25 and section 4.4 pull against each other, and section 4.4 wins: the context menu is a popup whose
command is *about* the selection, so a press on its Copy row is a press that means "pick this command
for the selection", and a press that cleared the selection first would destroy exactly the text Copy
reads. A drop-down opened over a selection is the same shape. So the tier's answer on a press that
landed in a popup is that the press is not the owner's to manage - no owner selection begins, extends
or clears - and what the tier owns there is the modal hold below. That also keeps the two copy routes
the same command: Ctrl+C reaches `Host, bubble` without ever touching this tier, and the Copy row must
copy the same text through a press that does touch it. D17's closed set is about what may pre-empt a
window key, which a popup's press does not; the popup crossing is what D25 adds, and it adds exactly
these two things - the hold, and a tier that declines to manage.

- **The path root is the popup's content root, not the window's.** One `UiHost.FocusedControl` is
  shared by both trees today, and `PopupInputSink.Target()` (`PopupInputSink.cs:199-226`) is what makes
  that orderly: the popup's own focused control when it has one, else the first tab stop inside the
  content, else the content itself when it is focusable. `Dispose()` (`:167-193`) hands the focus back
  to the anchor when it still can, and clears it rather than leaving one pointing into a tree nobody
  can see. The window's control tree is therefore **off the popup's path** - not below the popup,
  absent from it - and a capture handler on a window control does not see a key the popup received.
- **It is the innermost popup that holds the keyboard.** `FindSinkForKeyDown` walks the sink stack
  newest-first (`UiHost.cs:2006`), and a `PopupInputSink` declines while a popup opened inside it is up
  (`:78` for presses, `:118` for releases). "The popup" therefore means the top of a stack, and the
  rule has to be written for a stack rather than for one popup.
- **The popup's tree gets no window tier of its own.** No `Window, capture` and no `Window, bubble`
  belonging to the popup: a popup is not a window here, and section 4.1's window pointer positions are
  empty for the same reason.
- **What "the owner sees it" excludes, exactly, and where a modal has to stand.** What wraps the
  popup's path is the owner's **host** tiers; the owner's `Window, capture` runs after it, which is what
  keeps accelerators losing to the popup, and the window's control tree is only entered when the popup
  declines a key. So a modal scope that has to cover a popup cannot live only inside its own
  container's capture pass, and the two halves are not the same rule:
  - **Keys** can be claimed at the host tier *or* by being an `IInputSink`, which is above everything.
    An `Overlay` is a modal that is a sink (`Overlay.cs:100`), and it stops a key reaching a popup's
    tree.
  - **Presses** can only be claimed at the host tier. The sink chain carries keys and typed text and
    nothing else - `IInputSink` has `ProcessKeyDown`, `ProcessKeyUp` and `ProcessTextInput`
    (`Core/IInputSink.cs:35`, `:49`, `:55`) and no pointer member - so an `Overlay` blocks a popup's
    keys and not its presses. For the half D25 exists to answer, the host tier is the only route.

  That is a rule the implementation has to honour, not a preference: a modal written as a container
  capture handler alone will not see a popup at all, and a modal that is only a sink will see its keys
  and not its presses. Both sides are worth a test. The hold is the whole of what the owner's capture
  side may claim on a press that landed in a popup: it does not clear or extend the owner's selection,
  which is the conflict above and section 4.4's case.

**"Holds the focus" is the logical truth, not the physical one.** No backend popup takes the keyboard:
Win32 shows the window without activating it, AppKit's popup window cannot become key or main, and
GTK4's popover hands keys back to the window that owns them (`PopupInputSink.cs:9-15`,
`PopupSession.cs:135-143`). The keys keep arriving at the owning window, and `PopupInputSink` is what
carries them into the popup's tree. An implementer who reads "the popup holds the focus" as a native
claim will look for a way to focus a popup window and will not find one.

**All of D25 assumes the popup takes input, and a display-only popup does not.** A popup that takes
neither keys nor presses never takes the focus, so it never becomes a path root at all: its sink is not
registered, no `FocusContent()` runs, and the owner's routing proceeds as though the popup were not
there. Recording that as a clause rather than leaving it to be inferred is the point - not every popup
is a path root, and a tooltip-like popup is the counter-example. See the follow-up at the end of
section 9; nothing about it is designed here.

Q9 is answered on both sides, and the pointer half needs no new sink member: the crossing is the
host's job, which is why `IInputSink` keeps its three key-and-text members even though a press in a
popup's tree now gets the owner's tiers.

## 4. Mouse

"The same general way" needs to be made specific, because three of the shapes genuinely differ:
targeting, pointer capture, and hover. Targeting changes one line; capture overrides the path but not
the ladder; hover is not routed at all. The context menu and drag and drop are the two existing proofs
- each with its own caveat, stated where it belongs.

### 4.1 Targeting, and the same ladder

A key event's target is the focused control, which the model reads from the host. A pointer event's
target is the result of `HitTest`, or the captured control when there is one. **That is the whole of
the difference.** Everything outside the target travels the same ladder in the same order, so a reader
who can predict a key press can predict a pointer press by changing one line:

| # | Tier | Keyboard | Mouse |
| --- | --- | --- | --- |
| 1 | Input sinks | an open menu owns the keyboard | none - a popup's outside-press is handled by the platform and the popup layer, not by a sink |
| 2 | `Host, capture` | the keys that destroy a selection (**D17**) | the press that manages a selection (**D17**) |
| 3 | `Window, capture` | Alt+mnemonic; menu accelerators (**D5**) | empty today (**D19**) |
| 4 | capture pass | the focused control and its ancestors, root first | the hit or captured control and its ancestors, root first |
| 5 | bubble pass, first node | the focused control: its bubble handlers, then its own handling | `CapturedControl ?? HitTest(location)` |
| 6 | bubble pass, rest | the same ancestors, nearest first | the same ancestors, nearest first |
| 7 | `Window, bubble` | shortcut lookup; focus traversal | empty today (**D19**) |
| 8 | `Host, bubble` | the selection's Copy; the application-wide handlers (**D6**, **D18**) | the context menu's host fallback (**D19**) |

**D19. Pointer events use the same ladder as keys, and the capture pass is, for pointer events, a place
nothing occupies yet.** The ordering is uniform because a ladder with two exceptions in it is not a
model, it is three mechanisms with a diagram; the cost of uniformity is one empty loop over the path
when no control on it overrides the pass, which is the cost the same pass has for keys.

The honest note is that no control in the tree overrides the pointer side of it today. A splitter's
divider and a split container's drag both resolve to "the hit control", which the target line already
delivers; a modal overlay blocks presses with an `IInputSink` above the ladder rather than by
intercepting them in it. The pass is there because it is the first place a container's "I want to see
this press before my child" would go - and because leaving it out would mean a control that wanted it
had to invent a mechanism of its own, which is how a toolkit ends up with three.

The window's pointer sides are empty, and the reason is worth writing down rather than leaving a gap
in the table. The one candidate - the platform's own non-client handling - is not on the ladder at
all. A borderless window's resize band is answered in `WM_NCHITTEST` and never reaches a control
(`Win32WindowBackend.cs:2729`); the caption drag is a control's press that hands the gesture to the
system move loop (`Window.TryBeginDrag`, `Win32WindowBackend.cs:1299`), which is exactly why
`ProcessCaptureLost` is a recovery path rather than a tier. So `Window, capture` is not where that
work would go, and treating it as that would send a reader to implement something the platform already
owns. What would legitimately occupy it is a window-level gesture the UI itself owned - a resize grip
or an in-client move handle driven by the toolkit rather than by the platform - and today none does.
`Window, bubble` has no candidate at all: a window-level default for an unclaimed press would be a
second, competing hit test, which is the thing the path exists to avoid. Both sides stay in the ladder
so that the ordering is one rule; neither has an occupant, and both say so here rather than in the next
reader's question.

The wheel is on this ladder too, and it is the one row of it that keeps a legacy shape: every node on
the bubble pass is offered its own `OnMouseWheel`, not only the target, because the containers that
act on a turn are the ones above the control under the pointer. The target rule above is untouched -
a wheel is aimed at `CapturedControl ?? HitTest(location)` like any other pointer event - and a
control that claims the turn still stops it where it was claimed. D13's carve-out is the decision;
this paragraph is only where a reader looking for the wheel in section 4 finds it.

Q7 and Q8 are settled by this.

### 4.2 Pointer capture is a path override

"Pointer capture" is `CaptureMouse`, not the capture pass - 3.1 names the two separately and says why.
It is real and in use
(`Button.cs:164`, `ColorPicker.cs:846`, `ColorPicker.cs:1164`), and
the host sets it on *every* press as well (`UiHost.cs:1516`), so the pressed control keeps receiving
moves and the release even when the pointer leaves it. In this model that is not an exception to
routing; it is an input to it:

```
target = CapturedControl ?? HitTest(location)
path   = target and its ancestors
```

Pointer capture changes the second line and nothing else. It is not a tier skip: `Host, capture` and
`Window, capture` have already run by the time the target is chosen, and `Window, bubble` and
`Host, bubble` still run when the tree is done with the event. A capture that took the host's tiers
with it would be a fourth input mechanism hiding inside the second one.

Three decisions fall out, and they are the interesting part:

**D7. A captured control's ancestors stay on the path.** Pointer capture overrides *which* control is
the target; it must not remove that control's containers from the walk, or a drag that escapes a panel
would be invisible to the panel and to any modal scope above it. The DOM's `setPointerCapture`
behaves the same way for the same reason.

**D8. Pointer capture does not suppress the capture pass.** A modal dialog that captured the pointer
must still be able to see a press its child is about to receive; ending the dispatch on behalf of a
pointer capture is how a keyboard trap becomes a pointer trap as well.

**D9. A lost pointer capture ends the path, and does not synthesize a release.** `ProcessCaptureLost`
(`UiHost.cs:1607`) already clears the pointer capture without raising a release, and its remark says why: the
platform owns the gesture, and a control told its drag ended would act on an ending the user never
performed. The routing layer must not "helpfully" deliver a release to close the gesture - the
existing comment is a bug fix, not an oversight (`Win32WindowBackend.cs:2078` for the trigger).

### 4.3 Hover and enter/leave - the first exception

Hover is the one pointer path that is derived rather than routed, and it is the first of the two
places where the ladder above does not apply. `SetHovered` builds the ancestor chain from
`HoverIncludesChildren` and raises leave deepest-first and
enter shallowest-first (`UiHost.cs:1625-1655`). That is the right shape and it stays.

**D10. Enter and leave are state, not routed events - they are not on the ladder at all.** They get no
capture pass, no `Handled`, and no `DefaultPrevented`, and no tier sees them. A container cannot stop
propagation for "the pointer entered my descendant": the answer is a property of where the pointer is,
not of who acted on it, and an enter/leave pair that could be refused is how a toolkit ends up with a
control that keeps its hover highlight after the pointer has left. What changes is only that the chain
is computed by the same helper the paths are: one walk, three users.

**D11. Hover keeps tracking while a pointer capture is held, and that is a known inconsistency to
keep.** A held button that is dragged out of receives move events from the pointer capture while the hover
chain already reports the pointer as having left it. It is observable today, and the alternative -
freezing hover for the duration of a pointer capture - would take the highlight off every other
control for as long as the user holds the button down. Named here so that it is not later "fixed" as
a bug in the routing layer.

### 4.4 The context menu - the second exception, and the proof

`UiHost.ProcessContextMenu` is the proof of concept: control, then host handlers, then the selection's
Copy, with `RaiseContextMenuOpening` walking to the nearest ancestor that has a handler. It is also the
second exception to the ladder, and the honest way to say it is that the context menu already has the
two tiers and does not have the path: it looks up the nearest ancestor with a handler rather than
walking every ancestor, and it is entered from the platform's own message rather than from a routed
press. Nothing about it changes except that it should be expressed as a call into the same chain, with
the pointer position as the target selector and the selection's Copy as `Host, bubble`'s action. If the
chain cannot express the context menu, the chain is wrong; expressing it through the chain is the first
test of the shape, while it is still one method.

### 4.5 Drag and drop

`DragDropRouter` already walks upward from the hit control until a container accepts the payload,
treating `DragDropEffects.None` as "declined, ask my parent" (`DragDropRouter.cs:186-232`). That is a
bubble pass with an accept predicate, written before any of this was proposed, and it is the second
proof of concept. It is not on the ladder at all: drag and drop arrives through the feature's own
router rather than through the host's pointer entry points, so it borrows the shape without needing
the tiers - and it does not need the capture pass, because a drop target has nothing above it that
must act
first. It also shows that the shape works without any member on `Control` - the whole feature is a
package with per-control state in a `ConditionalWeakTable` ([FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) section 5.6).

Left alone in this plan, with one expectation: the shared path helper replaces `DragDropRouter`'s
private `HitTest` walk, so the tree has one definition of "the ancestors above this control".

## 5. Questions

Stated as questions. Q1, Q2, Q3, Q4, Q5, Q6, Q7, Q8, Q9 and Q10 are settled - Q2, Q3 and Q4 by **D21**,
**D22** and **D23** in section 3, Q5 by **D24** and Q9 by **D25** in section 3.4, Q6 by **D20** in
section 3.3, Q1, Q7 and Q8 by **D17** and **D18** in section 3.4, and Q10 by **D19** in section 4 - and
are kept below as the questions they were, so the reasoning is not lost.

**Q1. Which control's selection does Ctrl+C at `Host, bubble` copy - the focused control's,
the aggregate's, or the aggregate only when the focused control declined?** Answered by **D18**:
ownership decides, not precedence. A selection confined to one control belongs to that control, and
one spanning controls belongs to the host - so the question "which wins" does not arise, because
exactly one of them owns the gesture. The case that made this hard, an aggregate masked by a focused
control's own caret selection, is the case where the two are not actually competing: if the user
selected inside one field, that field owns it and there is no aggregate to mask; if the selection
spans controls, no single field owns the whole. The implementation half is real, though - a control
must claim a consuming command only when it performed it (D18 spells out the `TextBox` line that has
to change).

**Q2. Does a capture handler that stops propagation stop the text that would have followed the key,
and can it say no?** Answered by **D21**: it does, and `Handled` is the right thing to hang that on.
Returning true from `ProcessKeyDown` today prevents `WM_CHAR`
(`Win32ApplicationBackend.cs:587-609`) and cancels a live IME composition
(`Win32WindowBackend.cs:1440-1451`). A capture handler that calls `StopPropagation()` alone therefore
silently changes what a text box receives, on one platform, in a way that is not visible in the
event - and the answer is that this is the intended meaning of claiming a key, not a surprise to avoid.
The "you may see this key, but the text that follows is still the target's" case does not get a third
flag: a handler that only watches leaves `Handled` clear, and one that skips the target's own handling
without claiming the key calls `PreventDefault()`, which is defined not to stop the text. What D21 adds
is the obligation this question exposed - the Windows half is verified and the AppKit and GTK4 halves
are assumptions until the real-hardware matrix answers them.

**Q3. Does auto-repeat run the chain, and is there a repeat flag?** Answered by **D22**: repeats run the
chain exactly as a fresh press does, and `KeyEventArgs` grows `IsRepeat`, sourced from bit 30 of the
Windows `WM_KEYDOWN` `lParam`, `NSEvent.IsARepeat` on AppKit, and synthesised on GTK4 if its key signal
has nothing to read. Windows sends repeated `WM_KEYDOWN` for a held key and the host routes each one
identically, so a capture handler sees a held key as a stream and must dedupe itself; the flag is what
lets it stop guessing. A control's built-in handling already depends on the absence of a flag: `Button`
presses on key-down and clicks on key-up, so a repeat is a press with no click, which is correct by
accident today and becomes a choice `Button` can make on purpose. The decision stays with the control,
not the routing layer.

**Q4. Which path does the release travel?** Answered by **D23**, by following the DOM, which remembers
no path at all: a key release goes to the currently focused control (`UiHost.cs:1807` today), and a
pointer release goes to the hit test or the pointer capture's owner, which the host already sets on
every press - focus plays no part in the pointer half. The candidate this question was written around -
remembering the path a press travelled, the way `_keysTakenBySinks` remembers which sink took which
key - is rejected for being incompatible with the model being followed, and with it goes the
sub-question about a remembered node that has been removed, disabled or hidden. The cost is
keyboard-only: a `Button` activated by Space or Enter that loses the focus between press and release
never gets its release; a browser does the same, and D23 says so out loud for keys because it will look
like a bug. A pointer release is never affected by the focus.

**Q5. Are the menu bar's accelerators a control or a window concern?** Answered by **D24**: they stay
at the window tier, where D5 put them for a platform reason, but a **disabled item stops claiming its
shortcut**. The reasoning that said a greyed-out command must not silently do something else is
reversed on the record, because the alternative it was protecting - a key blocked by design - is
`PreventDefault()`, and because a disabled item swallowing a key is the swallower problem in menu form.
The key now carries on down the chain to the tree, which is a small change to
`MenuBar.TryInvokeShortcut` and a large change in what a shortcut means - Q5's own prediction, kept.

**Q6. How does a container opt into the capture pass?** Answered by **D20**, in two parts, because
there are two kinds of code asking. The question as it was asked: the candidates are an interface the
container implements (D3), a per-control registration on the host, or a property analogous to
`HoverIncludesChildren` - and the interface, the recommendation when this was written, has a cost: a
container cannot decide at run time, so "capture while this dialog is modal" needs either a second
container or a boolean inside the handler. What does a control that wants to capture for one window
only, or for the lifetime of one gesture only, write?

The answer splits by who is writing the code. A **subclass** overrides `OnInputCapture` or
`OnInputBubble`: the container is the thing that owns the behaviour, it is compiled once, and the
override is where the container decides whether to call `base` and let the application's handlers see
the event. **Application code** subscribes `AddInputCaptureHandler` or `AddInputBubbleHandler` on the
control it already has: it owns no type, and it needs to attach and detach at run time. Neither of the
other two candidates is needed, and the run-time case the interface could not answer is now a `using`
scope rather than a second container:

```csharp
using var capture = dialog.AddInputCaptureHandler((sender, e) => { ... });
```

What remains open is narrower and worth stating: a container that both overrides the virtual and is
subscribed to by its own application has two places to reason about, and the override's `base` call is
what decides whether the second runs. That is a rule to document in the developer guide, not a
mechanism to add.

**Q7. Does a pointer event have a window tier at all?** Settled by **D19**: it has both positions in
the ladder, and neither has an occupant. `Window, capture` is not the home of the platform's
non-client handling - that is above the ladder, between `WM_NCHITTEST` and the system move loop - and
what would legitimately go there is a window-level gesture the UI itself owned, such as a resize grip
or an in-client move handle, which nothing implements today. `Window, bubble` has no candidate,
because a window-level default for an unclaimed press is a second hit test. The positions stay so
that the ordering is one rule; the occupants are named in 4.1 rather than discovered later.

**Q8. Does the capture pass exist for pointer events in practice?** Settled by **D19**: it exists
because the ladder is uniform, and it is unexercised because nothing in the tree implements it - a
splitter's divider and a split container's drag both resolve to "the hit control", which the target
line already delivers, and a modal overlay blocks presses with an `IInputSink` above the ladder. That
is stated as a known gap in 4.1 rather than left to be inferred, and the first container that wants to
see a press before its child is what would close it.

**Q9. Where does this sit for a popup's separate tree?** Answered by **D25**, on both sides, and it
takes the whole question to do it. A popup's tree is a path of its own, threaded **inside the host
tiers and ahead of the window tiers**: the owner's `Host, capture` and `Host, bubble` wrap it, the
popup's own host tiers sit inside them for the popup's own selection, and the owner's `Window, capture`
- the menu bar and the accelerators - only runs after the popup has declined the key. The keyboard half
therefore keeps `PopupInputSink`'s existing contract (a declined key still reaches the menu bar and the
shortcuts; a claimed one stops), and "the popup holds the focus" is recorded as the logical truth
rather than a native one, because no backend popup takes the keyboard.

The pointer half is where D25 is a **change** and not a description. A popup has its own `UiHost`
(`Win32PopupWindow.cs:53`, `AppKitPopupWindow.cs:46`, `Gtk4PopupWindow.cs:72`), and today a press in a
popup's tree is handled wholly by that host - `Win32PopupWindow.cs:577`/`:582` - so the owner's tiers
never see it. Under D25 the owner's host tiers wrap the press, which is how a window-level capture
handler comes to intercept a popup it did not open, and how a modal layer holds a press aimed at one.
What the owner's capture side does *not* do on that press is manage its selection: a press that picks
a command for the selection cannot also mean there is none (**§4.4** is the proof, and D25 records the
resolution). It needs no new sink member either: `IInputSink` keeps its three key-and-text members and
the crossing is the host's job. What the answer excludes is worth stating so it cannot be read too
broadly - see D25's last bullet on what wrapping the path does and does not include.

**Q10. Can the host's selection press handling move after the tree, or does it have to stay before
it?** Answered by **D17**: it stays before the path, and it is the input `Host, capture` exists for.
Today `ProcessMouseDown` decides whether a press starts, extends or clears the host selection, and
starts the drag, *before* the control under the pointer is told about the press
(`UiHost.cs:1519-1555`). Moving it to `Host, bubble` would let a control consume a press the
host would have used to begin or extend a selection - which is precisely the case the user's question
was pointing at - and it is the one thing a control must not be able to take away, because while a
selection is active the selection is what the press means.

## 6. What does not change

The layer is additive, and that is the correction worth keeping on the record: there is no migration.
The per-control `OnKeyDown` overrides are numerous - 19 files, 22 overrides - and the answer is not to
walk them one at a time. It is that none of them has to move.

**D12. The old path keeps working, unchanged, at the target.** The target's `RaiseKeyDown` ->
`OnKeyDown` is still called, with the same args type, from the bubble pass's default body at the node
that is the target - through `RaiseKeyDown` rather than `OnKeyDown`, so the `EffectiveEnabled` gate
still applies - and `e.Handled` from an application handler still implies `DefaultPrevented` there.
An existing control that overrides `OnKeyDown` and sets `e.Handled` needs no change at all: its
override is what the default bubble body dispatches, and the bubble handlers around it are the only
thing that appeared. No existing control needs a change to keep behaving as it does, which is what
makes each stage below independently shippable.

**D13. Only the target receives the legacy override. Ancestors receive the new virtuals and nothing
else - with the wheel as its one carve-out.** Extending `RaiseKeyDown` to ancestors would make every
existing override fire from controls that were never meant to see the event, and `TabControl`'s
Left/Right cases are the concrete example of what that breaks. This is not a rule the walk has to be
careful about - it is structural. The default body only dispatches the legacy virtual when
`e.Target` is the node it is running on (3.3), so an ancestor cannot reach it by construction, and a
future edit to the walk cannot reintroduce the hazard without deleting that test. A control
participates in the bubble by overriding `OnInputBubble`, or by having a handler subscribed to it,
never by having its `OnKeyDown` called from above.

**The carve-out is the wheel, and it preserves a shape that predates the route.** The rule above is
about keys and about the pointer events the route introduced, and it holds for all of them. It does
not hold for the wheel, because the wheel's handling was never a per-target decision: `UiHost`
walked the hit control's ancestors and offered each one its `OnMouseWheel` before this document
existed, and `Panel`, `ScrollBar`, `VirtualList`, `TabControl` and the rest act on `OnMouseWheel` as
*ancestors* of whatever is under the pointer. A wheel over a label inside a scrolling panel has to
reach the panel, or the turn does nothing at all. So the wheel keeps that shape inside the route: it
travels the same capture and bubble passes as every other event, and the default body of
`OnInputBubble` dispatches `RaiseMouseWheel` at every node on the bubble pass instead of only at the
target. The gate is the `e.Kind != InputEventKind.PointerWheel` test in that body (`Control.cs`), and
it is the only place an ancestor reaches a legacy virtual. This is not a second mechanism: the
containers were written for it before the route existed, and moving them onto `OnInputBubble` would
break every application control that overrides `OnMouseWheel` for the same reason. The alternative - a
`Target`-only wheel - is not merely a preference: it fails the existing wheel suite, because a panel
with no vertical range stops scrolling horizontally once the ancestor walk is gone. The behaviour is
therefore preserved rather than chosen, and a future stage that wants to move the scroll containers
onto `OnInputBubble` would delete this carve-out rather than add to it.

**A control handles a given key in one place, and that is now a consequence rather than a convention.**
`OnKeyDown` is where a control's own handling of a key lives because it is the only place it can
fire - the dispatch reaches it at the target and nowhere else - and `OnInputBubble` overrides are what
a container uses to act on behalf of its descendants, which D13 confines to ancestors. A control that
wrote the same key into both would act twice, and controls are not written that way; the mechanism is
what makes that true rather than a rule someone has to keep in mind.

**The build is six stages, ordered by what depends on what rather than by what has to be rewritten.**
Each ships on its own, and none of them touches a control that is not part of it.

| # | Stage | Scope | Done when |
| --- | --- | --- | --- |
| 1 | The path and the bubble | `InputEventArgs` with its `Target`, `OnInputCapture`/`OnInputBubble` and their handler pairs, a path computed for keys; the bubble pass walks from the target up and its default body dispatches the legacy virtual at the target; the input `Raise*` dispatchers returned as `void`; no capture pass yet | A panel that overrides `OnInputBubble`, or has a handler subscribed, sees every key its focused child saw and did not claim - the walk follows the flags, so a key the target claimed stops there, which is D1 and D2 working as designed; a control's existing `OnKeyDown` still runs, exactly where it did, and nothing else in the tree behaves differently |
| 2 | The capture pass | the capture half, opt-in; `Tab` and the Alt+mnemonic move from host policy into it; a disabled menu item stops claiming its shortcut and the key falls through to the tree (**D24**) | Alt+F opens the File menu with a text box focused, and the text box never sees the key; with the File menu's Save disabled, Ctrl+S is delivered to the focused control instead of vanishing |
| 3 | The two axes | `StopPropagation()` / `PreventDefault()` / `DefaultPrevented` on the args, with the legacy implication at the target (**D2**); `KeyEventArgs.IsRepeat`, sourced or synthesised per backend (**D22**); the text and composition follow `Handled` on all three backends (**D21**) | A text box's read-only state is expressed as `PreventDefault()` alone instead of a `Handled` that lies about having acted; holding a key in a capture handler sees `IsRepeat` true after the first press |
| 4 | The host's two sides | `Host, capture` takes the press that manages the selection (already true, now stated - **D17**, **D18**); `Host, bubble`'s Copy reaches Ctrl+C after the tree declined; the context menu is re-expressed through the chain | Ctrl+C copies a three-control selection from the keyboard and a single focused text box still copies its own; the context menu's dismissal matrix is unchanged |
| 5 | Pointer events | route press, release and move through the same ladder in the same order (**D19**), including the pointer capture override (**D7**-**D9**); merge the wheel's private walk, keeping its per-container dispatch (**D13**'s carve-out); enter/leave onto the shared helper | A panel overriding `OnInputBubble` sees a press on its child, and a right-click still reaches the context menu unchanged |
| 6 | Popups and menus | the sink row names whose key it is rather than delivering it: `PopupInputSink` and `MenuView` answer with the path they own, and the host walks it - the popup's content root down to its focused control, inside the owner's `Host, capture`/`Host, bubble` and ahead of the window tiers (**D25**); the popup's own host supplies the two tiers just inside the owner's, and the window's control tree is off the popup's path; a press into a popup's tree runs the owner's host tiers too, with a modal layer holding it at the host tier because `IInputSink` carries no pointer member, and with the owner's capture side leaving its selection alone so the context menu's Copy still has something to copy; a popup that takes no input never becomes a path root | A key inside a popup reaches the popup's ancestors and the owner's host tiers, and the popup's own host bubble side copies a selection that lives inside it; a popup opened inside another takes the keyboard from it; an `Overlay` stops a popup's key and, through the host tier, its press; pressing a context menu's Copy row copies the selection the menu was opened on, and a press inside a popup leaves that selection intact; a control hosted in a menu row behaves like one in a popup |

**D15. Text input is not routed in this plan.** `ProcessTextInput` keeps its sinks-then-focused-control
route, and the chain does not carry characters. Character entry is a different stream (composition,
dead keys, multi-character commits), and routing it "the same way" would mean deciding what a
container can do with a committed syllable - a question with no good answer today. What the plan does
require is that a key consumed in the capture pass stops the text that follows, on every backend,
which is **D21** (and the two backends it is unverified on are on the matrix in section 8).

**Two defects become expressible, and neither is a prerequisite.** `TabControl`'s `Key.Tab` cases are
dead because the host answers Tab before the control sees it, and `ColorPicker`'s popup fields re-enter
the host with `Host?.ProcessKeyDown(Key.Tab)` because the model gives them no way to ask for the next
step. Both are evidence of the missing layer, and both are better said once it exists - the dead cases
deleted, the re-entry replaced by whatever the model provides - but the layer does not need either to
land, and neither control changes for it. They are follow-ups, and the layer is proved by what it makes
expressible rather than by workarounds it forces someone to remove.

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
control is that kind of thing, which is why D20 puts the virtuals on `Control` rather than reaching
for the interface section 5.5 would otherwise prescribe. Read that way, the interface was the
mechanism that needed justifying, not the virtual.

**The cost is still real and is reported rather than argued away.** A virtual costs a slot on **every**
`Control` subtype, whether or not it participates, where an interface costs per *implementer* - that
is the price D3 identified correctly, and D20 pays it for one mechanism instead of two and for the
participation rules in 3.3, which an interface could not express. What bounds it: the two delegate
fields are null until subscribed and the default bodies are a null check and an invoke, so a control
with nothing subscribed allocates nothing beyond the fields themselves, and the slots are inherited
from `Control` rather than added per subtype.

The obligations on the implementing pull request:

- report the measured NativeAOT delta on the `Kolvir.Minimal` fixture, per section 8 - the expected
  delta is two virtual slots and their delegate fields on `Control`, where an interface would have
  cost per implementer, and it needs a number rather than an expectation;
- state which rung each step sits on if any step diverges;
- say in the pull request that the policy's first exception applies, rather than that section 5.5's
  interface rule was departed from - the distinction is what stops a later reader reopening it;
- do not put the routing in a feature package. Unlike drag and drop, this is not optional telemetry
  or a rare capability: if the host does not route, nothing can opt in, and putting the seam in a
  package would mean every application has to name it to get a key press.

## 8. Risks

**A routing layer is easy to design and hard to prove.** This is the risk that matters, and the
codebase says so in its own comments: the capture-lost path exists because a pointer capture
outliving its press meant "the window dragged by its own drag region stops scrolling until something
else presses and releases inside the UI" (`UiHost.cs:1810-1835`), which is a bug found on hardware, in
a combination nobody wrote a test for. The equivalent failure mode here is a node that stops
propagation in the capture pass in a situation the author did not picture - a menu that stays open, a
popup that closes during the walk, a control removed by a handler - and the symptom is a key that
stops doing anything in one control, on one platform, after a sequence of three actions.

The mitigations are structural rather than aspirational:

- the path is computed once per event and is not mutated during the walk, so a handler that moves the
  focus or closes a popup cannot make the walk visit a node twice or skip one. The path is a buffer
  on the host rather than a fresh array, so the walk reads a buffer that only a *nested* route could
  write, and a nested route gets a buffer of its own - see **Performance** below;
- a node that has been detached, disabled or hidden since the path was computed is skipped rather than
  called, which is the same rule `SetFocus` and `MoveFocus` already apply;
- the sink stack is still re-read live, because a sink may remove itself while handling the event
  (`UiHost.FindSinkForKeyDown`'s own remark) - the one place the existing code already pays for
  reentrancy and the new layer must not undo it.

**A parent that swallows a key is a keyboard trap.** The capture pass makes it easy to
write a container that takes Tab, or Escape, and never gives it back. Nothing in the platform takes a
key back once a handler has stopped its propagation, so the design's only defence is that the pass is
opt-in and named. It is worth saying in the developer guide that a container that captures must have a
case in which it leaves the event alone.

**Ordering changes that look like bugs.** D5 keeps accelerators at the window tier, which preserves
today's ordering; D24 changes what a *disabled* item does there, and that is a visible behaviour change
on three platforms at once - a key that used to vanish now reaches the tree. It is deliberate, it is
scoped to the capture stage, and it needs a line in the release note rather than being discovered.
Moving the tier itself would be a different change and should be its own pull request with its own
note.

**Performance.** A path allocation per key press and per pointer move is the kind of cost this
repository measures - `ProcessMouseMove` runs at pointer rate, and the hover chain is two reusable
lists allocated once per host (`_hoverChain`, `_previousHoverChain`, `UiHost.cs:52-53`) for exactly
that reason. The path is a buffer per host for the same reason: `_inputPaths` (`UiHost.cs`) keeps one
`Control[]` per nesting level of the route, a walk fills the buffer of its own level and reuses it for
every event that level sees, and a buffer is only replaced when a path is deeper than that level has
ever been. The levels are what makes the reuse safe. A route is not reentrancy-free - a key or bubble
handler can call `ProcessKeyDown`, `ProcessMouseDown` or `ProcessContextMenu` again - so a single
shared buffer would be rewritten under the outer walk and the rest of that walk would visit the wrong
nodes, silently, and only under a handler that routes. Giving each nesting level its own buffer is
the separation the two hover lists keep between previous and current, extended to as many levels as
handlers actually nest. Measured over 10,000 `ProcessMouseMove` calls with
`GC.GetAllocatedBytesForCurrentThread()`, a move on an eight-node path went from **248 bytes to 160**,
and the 160 is the same on a two-node path - the residual is the event object and the entry point's
closure, not the path, so the cost no longer grows with the tree. The first event at a depth a level
has not seen, or at a nesting level that has not run yet, does allocate that one buffer; the steady
state allocates nothing. `InputRoutingTests` pins both halves: the move allocation is asserted equal
at two depths, and a handler that routes a second event is asserted not to disturb the outer walk.

Skipping the path when nothing can see the event is harder than it was under D3:
a virtual on every control cannot be asked "does anything on this path participate", so the flag has
to move from "is any observer registered" to "has this host allocated its path yet", and the cheap case
is a virtual call whose default body is a null check and a target comparison. The per-subtype
bookkeeping that would restore a strict flag - a counter of subscriptions and overrides - is not worth
a field on `Control` to avoid that; measuring whether it is needed belongs with the NativeAOT
obligation in section 7.

**The synchronous `Guard` boundary.** Every host entry point runs inside `Guard`
(`UiHost.cs:3031`), so an exception in a routing node reaches
`Application.AddUnhandledExceptionHandler` rather than unwinding into the platform's message
procedure. A new pass is a new opportunity for a user handler to throw in a place that used to be
outside the tree; the pass must stay inside `Guard`, and a throwing observer must not abort the walk
for the rest of it - the current `Guard` has no per-node recovery, and this layer is where that starts
to matter.

**Testing.** A headless scene can drive `ProcessKeyDown`/`ProcessMouseDown` and assert on what each
node saw, which is the right place for the routing rules - `ControlModelTests`' Tab-order cases and
`ColorPickerTests`' focus-out case are the template. What a headless test cannot prove is the platform
half, and the list of checks that must be run on hardware before the feature is called done is:

- that a key consumed in the capture pass stops the composition, and the text after it, on **macOS and
  GTK4** - Windows is verified (`Win32ApplicationBackend.cs:587-614`,
  `Win32WindowBackend.cs:1435-1455`) and the other two are D21's assumption, with a live IME
  composition open when the key is claimed. Stage 3 built both: AppKit returns from `KeyDown` before
  `interpretKeyEvents:` and resets its mark, GTK4 returns from `key-pressed` before the IM context
  filters the key and resets its context. That is the code path, not the measurement - it says the
  library stops offering a claimed key to the input method, and it does not say what a real input
  method with a candidate window open does about it, which is the check that still has to happen;
- that `IsRepeat` is true for a held key on all three platforms, and which platform had to synthesise
  it - GTK4's key signal carries no flag this document could find (D22). Stage 3 sources it from
  `lParam` bit 30 on Windows and `NSEvent.IsARepeat` on AppKit, and synthesises it on GTK4 by
  comparing each press against the key whose release has not arrived, so GTK4 is the one to watch:
  its answer is a pattern match, not the platform's own;
- that a pointer capture lost to the system does not deliver a release;
- that Alt+F reaches the bar on GTK4 where the popup's popover may hold the focus;
- that a disabled menu item's shortcut reaches the focused control, and reaches nothing when no
  control claims it (D24).

Those belong on the real-hardware matrix in [TESTING-RUNBOOK.md](TESTING-RUNBOOK.md), and the pull
request should name the checks it performed rather than claiming the suite covers it. Stage 3's pull
request names none of the first two as performed: they were read out of the backends and are on this
list.

## 9. What this document does not decide

Recorded so the next reader does not look for them. The vocabulary is settled - `Handled`,
`DefaultPrevented`, `StopPropagation()`, `PreventDefault()`, `OnInputCapture`, `OnInputBubble`, and
"capture" and "bubble" for the two passes - and so is where a popup's separate tree hangs, which is
D25: it is not on this list. What is on it: whether `InputEventArgs` is a class or a struct, and
whether the path is stored on the host or passed to the passes. Those are implementation decisions
inside the shape, and none of them change what sections 3 and 4 set out.

**The wheel's walk was on this list and is now settled.** Stage 5 asked whether the wheel keeps its
`MouseEventArgs.Handled` walk as a special case while the rest moves, and the answer is yes - the
private walk in `UiHost` is gone and the wheel travels the shared route, but every node on its bubble
pass is still offered its own handling. That is a permanent exception rather than a release: dropping
it changes what a wheel over a label inside a scrolling panel does, which the existing wheel tests
catch. D13 carries the carve-out and the reason, and it is the one place an ancestor reaches a legacy
virtual.

### A tooltip-like popup - recorded, not designed

The ask: a popup should be designatable as **tooltip-like** for both keyboard and mouse. It sits here
because it is not decided, and because it touches D25's premise - all of D25 assumes a popup that takes
input. Nothing below designs it. What follows is the current state, because it is uneven and whoever
picks this up would otherwise rediscover all of it.

**The pointer half exists, but not on every backend.**

- `Popup.TakesPresses` is a `bool?` (`Popup.cs:158`), and null follows `DismissOnOutsideClick`
  (`:398`) - so a popup that dismisses on an outside press takes that press.
- Win32 acts on it: `WS_EX_TRANSPARENT` when it is false, with the reason already in the comment -
  "A tooltip must not swallow the press that was meant for the control underneath it"
  (`Win32PopupWindow.cs:276-279`).
- AppKit acts on it: `IgnoresMouseEvents = !_takesPresses` (`AppKitPopupWindow.cs:121`).
- **GTK4 does not.** `_takesPresses` is assigned and exposed and never read - `Gtk4PopupWindow.cs:78`,
  `:90` and `:155` are its only occurrences - so a tooltip on GTK4 would still swallow clicks over its
  own rectangle. What a popover uses to be pick-through is part of what this follow-up has to answer.

**The keyboard and focus half exists nowhere.** `PopupSession.ListenForKey()` (`:196-205`)
unconditionally builds a `PopupInputSink`, adds it to the host and calls `FocusContent()`, which puts
the focus into the popup's tree. There is no option to skip it, and setting the content's
`Focusable = false` does not help: `Target()` falls through to the first tab stop and then to
`_content` itself (`PopupInputSink.cs:199-226`).

**The API cannot express the combination its own interface documents.** `IPopupService.cs:80-82`
states the intent - "A tooltip is dismissed by an outside press but must let that press reach the
control underneath it, so it takes nothing and dismisses." But `PopupOptions` exposes only
`DismissOnOutsideClick` (`PopupOptions.cs:139`), and that one flag drives both, so `ShowPopupAsync` can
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
