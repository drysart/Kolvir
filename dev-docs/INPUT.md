# Input routing - design plan

One chain from the root of the tree to the control an event is aimed at, walked twice - once inward,
where a container may take an event before the control sees it, and once outward, where each
container may watch or claim it afterwards - with a keyboard press and a pointer press both routed
through it.

Status of this document: **a plan, not a record.** Nothing described here is in the tree. It is
written to be argued with: the recommendation and its reasoning come first, decisions are marked
**D***n* and open questions **Q***n*, and a reader who disagrees with one of them should be able to
see exactly which case it was decided on.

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
  put.
- **Text is a separate stream and stays that way.** `ProcessTextInput` (`UiHost.cs:1836`) carries
  characters, not keys; composition, dead keys and the IME live entirely in it. The key press only
  reaches it by consequence: returning true from `ProcessKeyDown` keeps `TranslateMessage` from making
  a `WM_CHAR` (`Win32ApplicationBackend.cs:587-609`), and the Win32 backend cancels a live
  composition when the UI consumed a key (`Win32WindowBackend.cs:1440-1451`).

### 2.2 A pointer press

| Event | Target | Path | What can see it |
| --- | --- | --- | --- |
| Move | `_captured ?? hit` (`UiHost.cs:1472`) | none | the target only |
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
first:

```
root --- ... --- container --- parent --- target
     tunnel ---------------------->      (root first; opt-in; may end the dispatch)
            <---------------------- bubble  (target first; opt-in; may claim)
              the target's own handling   (skipped when the default is prevented)
```

- The **tunnel** pass walks root -> target. A node that takes the event ends the dispatch: the rest of
  the path is not asked and the target's own handling does not run. This is where Alt+F beats a text
  box, and where a modal dialog keeps keys from escaping.
- The **bubble** pass walks target -> root, after the target has had its turn. A node that claims the
  event stops the rest of the bubble. This is where a panel watches Ctrl+S, where a split container
  notices a key its divider child did not want, and where the selection is reached last.
- The target's own handling runs between them, and is skipped when the event was claimed in the
  tunnel or when the default is prevented.

The path is the same machinery for keyboard and mouse; only the *target* differs, and section 4 is
the whole of that difference.

### 3.2 Two axes, four answers

`Handled` and `DefaultPrevented`, independent of each other:

| `Handled` | `DefaultPrevented` | The node is saying | Answer |
| --- | --- | --- | --- |
| clear | clear | "not mine, carry on" - the observer case | `Ignored` |
| clear | set | "not mine, but nothing should act on it" - the modal or read-only case | `Blocked` |
| set | clear | "stop walking; let the target do its own thing" - a handler that acts and wants the control to act too | `Claimed` |
| set | set | "stop walking; nothing else happens" | `Handled` |

`Claim()` sets both, `Block()` sets the second, and an observer sets neither. The three answers the
design calls for are the rows of that table that have a name; the fourth row is the one a two-valued
enumeration has to invent a fourth value to express, and a pair of flags gets for free. Those names
are the document's vocabulary, not an enumeration: the API is the two flags plus the two helpers.

The mapping to the DOM is deliberate, because the two questions are the same two questions:

| DOM | Kolvir | Means here |
| --- | --- | --- |
| `stopPropagation()` | `e.Handled = true` | no further node is asked |
| `preventDefault()` | `e.DefaultPrevented = true` | the target's own handling is skipped |
| `cancel` / rollback | *nothing* | nothing is undone; a handler stops what has not happened yet and never undoes what has. The word "cancel" is not used for either flag, because there is nothing to roll back |

**D1. Two flags, not one "handled" boolean.** One flag cannot express "I want this key but there is
nothing to act on right now", which is the read-only field's Backspace and the modal overlay's
everything. It also cannot express "I acted, and the control below me may still act", which is the
difference between watching Ctrl+C and taking it. The two questions were already separate in the
code's own vocabulary - `KeyEventArgs.Handled` is consulted twice, once by the control
(`TextBox.cs:995`) and once by the host (`UiHost.cs:1784`) - and collapsing them is what makes every
observer a swallower.

**D2. `Handled` keeps its name, `DefaultPrevented` is new, and the old meaning of `Handled` at the
target implies the second during migration.** Section 6 has the details, but the rule is stated here
because it constrains the model: an installed application handler that sets `Handled` today expects
the control's built-in path to be skipped, and a release that quietly stopped skipping it would make
text boxes insert characters the application had filtered out.

### 3.3 Three answers, in code

The shape only - no implementation, and the names are the argument:

```csharp
namespace Kolvir;

/// <summary>One routed input event: a key, a pointer press, a pointer move.</summary>
public class InputEventArgs
{
    /// <summary>The control the event was aimed at.</summary>
    public Control? Target { get; }

    /// <summary>True while the inward pass is running, false for the outward one.</summary>
    public bool IsTunneling { get; }

    /// <summary>No further node is asked. The DOM's stopPropagation, and nothing more.</summary>
    public bool Handled { get; set; }

    /// <summary>The target's own handling is skipped. The DOM's preventDefault.</summary>
    public bool DefaultPrevented { get; set; }

    /// <summary>Handled and DefaultPrevented: this node did it and nothing else should.</summary>
    public void Claim() { Handled = true; DefaultPrevented = true; }

    /// <summary>DefaultPrevented only: not this node's key, but nothing may act on it.</summary>
    public void Block() => DefaultPrevented = true;
}

/// <summary>
/// A control that wants an event to pass through it on the way to, or on the way back from,
/// something below it. Implemented by the few containers that need it.
/// </summary>
public interface IInputObserver
{
    /// <summary>Inward pass: root to target. Taking the event ends the dispatch.</summary>
    void OnInputTunneling(InputEventArgs e) { }

    /// <summary>Outward pass: target to root, after the target has handled it.</summary>
    void OnInputBubbling(InputEventArgs e) { }
}
```

`KeyEventArgs` and `MouseEventArgs` derive from `InputEventArgs` and keep their own payload: `Key`,
`Modifiers`, `Location`, `Button`, `ClickCount`, `Delta`. Their existing `Handled` becomes the
inherited one - the same property, with one meaning instead of two.

Both interface members have default bodies, so a container that only tunnels (a modal dialog, a menu
bar) implements one and a container that only watches (a toolbar mirroring the selection, a page that
counts keystrokes) implements the other. This is the trick `IInputSink.ProcessKeyUp` already uses so
that adding the release half did not break existing sinks (`IInputSink.cs:40-53`).

**D3. Participation is an interface, not a virtual on `Control`.** Two reasons, and the second is the
one that matters here. The first is that capture is rare by design (D4), so the code is retained only
by the types that implement it, which is what [FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md)
section 5.5 asks for ("use an interface the control implements, never a virtual on the base class").
The second is migration: a new virtual on `Control` that every ancestor would now receive is a
behaviour change to every existing `OnKeyDown` override at once - `TabControl`'s Left/Right cases
would start running when a *child* has the focus, moving a selection the user did not touch. An
interface that nothing implements changes nothing until a control opts in, which is the whole point
of the migration path in section 6.

The counter-argument is on the record: [SELECTION-PLAN.md](SELECTION-PLAN.md) chose virtuals on
`Control` "to avoid casts and interface dispatch, and be AOT friendly", and that was right there
because every selectable control implements the contract. Here very few do. If the interface turns out
to be awkward in the two container cases that must implement it, a single virtual is a legitimate
fallback - but it is a decision to take deliberately, with a measured NativeAOT delta, not by
default.

### 3.4 Where the window and the host sit

Above the root, and distinct from it. The window's menu bar is a control that the host holds directly
(`UiHost.cs:648-652`) and hit-tests separately from `Root` (`UiHost.cs:2200`); a window shortcut is
not a control at all; the selection is a host object, not a node. So the path is root -> target, and
the window and host are two tiers above it:

| Tier | Runs | What lives there | Why there |
| --- | --- | --- | --- |
| Sink stack | before everything | `IInputSink`: open menus, popups, input blockers | A stack, not a tree. A popup's tree is a different root, so the popup's sink is the only thing that knows the keyboard belongs to it |
| Window, inward | after the sinks, before the path | Alt+mnemonic; menu accelerators (**D5**) | Native platforms answer these before the focused view, and on macOS they cannot be made to answer later |
| Path | tunnel, target, bubble | controls | The subject of the document |
| Window, outward | after the root's bubble | window-level default actions: shortcut lookup for anything the tree declined, focus traversal | What is left when nobody wanted the key |
| Host | last | the selection's Copy (**D6**); the application-wide handlers | Not a node on anyone's path, so it cannot be reached from inside the tree |

**D4. Capture is opt-in, rare, and has three named owners.** Alt+mnemonic, modal scope, and focus
traversal. If capture is a default virtual that every control implements, everything eventually
grabs a key in it - the panel that wants the arrow keys "so scrolling works" because handling them on
the child was more work, the form that wants Enter, the container that wants Escape. The evidence is
in the tree already: `Tab` is captured by the host for focus traversal, so `TabControl`'s answer to
Tab is dead code. Capture must stay a declaration that a container makes on purpose.

**D5. Accelerators are window-tier capture, not a late default action.** The DOM's ordering would put
them last: a text box that handles Ctrl+S wins, and the accelerator is the browser's default when
nothing did. That is a defensible design, and it is not available here, for a platform reason:
AppKit dispatches a menu item's key equivalent before the view ever sees the key
(`Shortcut.cs:9-22`), and the backend's answer is to feed the editing accelerators *back* into the
host with a synthesized `Modifiers.Control` (`AppKitApplicationBackend.cs:588-597`). An accelerator
that ran last on Windows and Linux would run first on macOS, so the same application would have two
behaviours. Keeping accelerators in the inward pass matches every native platform and keeps one
story. What it does not fix, and this document does not fix, is the disabled item claiming the key -
see Q5.

**D6. The selection is the host's, and it is last.** A selection spanning controls is scope, not an
element - the nearest thing this toolkit has to `document.getSelection()`. It belongs where the
context menu already puts it: after the control, after the application's handlers, in the outermost
tier. Pressing Ctrl+C over a three-control selection reaches the host through the bubble having been
declined by everything nearer, which is exactly the ordering the fallback in
`TextBox.CopySelection` (`TextBox.cs:506-512`) hand-codes today.

## 4. Mouse

"The same general way" needs to be made specific, because three of the shapes genuinely differ:
targeting, pointer capture, and hover. The context menu and drag and drop map onto the model directly,
and are here as the proof of it.

### 4.1 Targeting

A key event's target is the focused control, which the model reads from the host. A pointer event's
target is the result of `HitTest`, or the captured control when there is one. That is the only change
to the shape: the path, the two passes, the two axes, the three answers and the tiers are the same
machinery, and the same `InputEventArgs`-derived args travel it.

| | Keyboard | Mouse |
| --- | --- | --- |
| Target | `FocusedControl` | `CapturedControl ?? HitTest(location)` |
| Path | focused control and its ancestors | hit control and its ancestors |
| Sink stack first | yes - an open menu owns the keyboard | no - a popup's outside-press is handled by the platform and the popup layer, not by a sink |
| Window inward tier | Alt+mnemonic, accelerators | none (**Q7**) |
| Host tier, last | selection Copy, application handlers | the host's selection press handling (**Q10**), the context menu's host fallback |

A pointer event has no equivalent of the window's keyboard tiers, and it should not grow one: a
window-level pointer handler that could take a press before the tree is a second, competing hit-test,
which is the thing the path exists to avoid.

### 4.2 Pointer capture is a path override

`CaptureMouse` exists and is used (`Button.cs:164`, `ColorPicker.cs:846`, `ColorPicker.cs:1164`), and
the host sets it on *every* press as well (`UiHost.cs:1516`), so the pressed control keeps receiving
moves and the release even when the pointer leaves it. In this model that is not an exception to
routing; it is an input to it:

```
target = CapturedControl ?? HitTest(location)
path   = target and its ancestors
```

Three decisions fall out, and they are the interesting part:

**D7. A captured control's ancestors stay on the path.** Capture overrides *which* control is the
target; it must not remove that control's containers from the walk, or a drag that escapes a panel
would be invisible to the panel and to any modal scope above it. The DOM's `setPointerCapture`
behaves the same way for the same reason.

**D8. Capture does not suppress the inward pass.** A modal dialog that captured the pointer must still
be able to see a press its child is about to receive; ending the dispatch on behalf of a capture is
how a keyboard trap becomes a pointer trap as well.

**D9. A lost capture ends the path, and does not synthesize a release.** `ProcessCaptureLost`
(`UiHost.cs:1607`) already clears the capture without raising a release, and its remark says why: the
platform owns the gesture, and a control told its drag ended would act on an ending the user never
performed. The routing layer must not "helpfully" deliver a release to close the gesture - the
existing comment is a bug fix, not an oversight (`Win32WindowBackend.cs:2078` for the trigger).

### 4.3 Hover and enter/leave

Hover is already a chain, and it is the one pointer path that is derived rather than routed:
`SetHovered` builds the ancestor chain from `HoverIncludesChildren` and raises leave deepest-first and
enter shallowest-first (`UiHost.cs:1625-1655`). That is the right shape and it stays.

**D10. Enter and leave are state, not routed events.** They get no tunnel pass, no `Handled`, and no
`DefaultPrevented`. A container cannot claim "the pointer entered my descendant", because the answer
is a property of the pointer's position, not of who acted on it - and a cancellable enter/leave pair
is how a toolkit ends up with a control that keeps its hover highlight after the pointer has left.
What changes is only that the chain is computed by the same helper the paths are: one walk, three
users.

**D11. Hover keeps tracking while a capture is held, and that is a known inconsistency to keep.** A
held button that is dragged out of receives move events from the capture while the hover chain
already reports the pointer as having left it. It is observable today, and the alternative - freezing
hover for the duration of a capture - would take the highlight off every other control for as long as
the user holds the button down. Named here so that it is not later "fixed" as a bug in the routing
layer.

### 4.4 The context menu

`UiHost.ProcessContextMenu` is the proof of concept: control, then host handlers, then the selection's
Copy, with `RaiseContextMenuOpening` walking to the nearest ancestor that has a handler. Nothing about
it changes except that it should be expressed as a call into the same chain, with the pointer position
as the target selector and the selection's Copy as the host tier's default action. If the chain cannot
express the context menu, the chain is wrong; it should be migrated first, while it is one method, as
the first test of the shape.

### 4.5 Drag and drop

`DragDropRouter` already walks upward from the hit control until a container accepts the payload,
treating `DragDropEffects.None` as "declined, ask my parent" (`DragDropRouter.cs:186-232`). That is a
bubble pass with an accept predicate, written before any of this was proposed, and it is the second
proof of concept. It does not need the tunnel: a drop target has nothing above it that must act
first. It also shows that the shape works without any member on `Control` - the whole feature is a
package with per-control state in a `ConditionalWeakTable` ([FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) section 5.6).

Left alone in this plan, with one expectation: the shared path helper replaces `DragDropRouter`'s
private `HitTest` walk, so the tree has one definition of "the ancestors above this control".

## 5. Open questions

Stated as questions, with what would have to be true for each answer.

**Q1. Which control's selection does Ctrl+C at the host tier copy - the focused control's, the
aggregate's, or the aggregate only when the focused control declined?** Today the answer is a
two-step fallback written inside `TextBox` (`TextBox.cs:506-512`), which works only for text boxes.
The candidate rule is "the aggregate, if it is non-empty; otherwise the target's own copy", which
makes a multi-control selection reachable from the keyboard and leaves a single focused text box
copying what it always copied. What is not answered is what an aggregate *masked* by a focused
control's own selection should do - the user can see two highlights and only one of them copies.

**Q2. Does a tunnel that claims a key stop the text that would have followed it, and can it say no?**
Returning true from `ProcessKeyDown` today prevents `WM_CHAR` (`Win32ApplicationBackend.cs:587-609`)
and cancels a live IME composition (`Win32WindowBackend.cs:1440-1451`). A tunnel node that sets
`Handled` alone therefore silently changes what a text box receives, on one platform, in a way that is
not visible in the event. Is `Handled` the right thing to hang that on, or does the inward pass need
its own answer for "you may see this key, but the text that follows is still the target's"?

**Q3. Does auto-repeat run the chain, and is there a repeat flag?** Windows sends repeated
`WM_KEYDOWN` for a held key and the host routes each one identically, so a tunnelling node sees a
held key as a stream and must dedupe itself. Does `KeyEventArgs` grow an `IsRepeat`, or does the
routing layer stay a pure function of the key and leave repeat to the handler? Note that a control's
built-in handling already depends on the absence of a flag: `Button` presses on key-down and clicks on
key-up, so a repeat is a press with no click, which is correct by accident.

**Q4. Which path does the release travel?** Today, sinks then the *currently* focused control
(`UiHost.cs:1807`). The candidate is to remember the path a press travelled - the way
`_keysTakenBySinks` already remembers which sink took which key - and send the release down that path,
so a `Button` that pressed on key-down still gets its click if the press moved the focus. But a path
remembered across a focus change can name controls that are no longer reachable, so the rule also has
to say what happens when a node has been removed, disabled or hidden by the time the key comes up.

**Q5. Are the menu bar's accelerators a control or a window concern?** D5 puts them in the window
tier because the platform does. The consequence is that a disabled item still claims its shortcut and
nothing nearer can shadow it. Is that a property worth keeping ("a greyed-out command must not
silently do something else" - the current documented rationale), or should a disabled item claim the
key *and* let the tree see it? The second is a small change to `MenuBar.TryInvokeShortcut` and a
large change in what a shortcut means.

**Q6. How does a control opt into capture?** The candidates are an interface the container implements
(D3), a per-control registration on the host, or a property analogous to `HoverIncludesChildren`. The
first is the recommendation and has a cost: a container cannot decide at run time, so "capture while
this dialog is modal" needs either a second container or a boolean inside the handler. What does a
control that wants to capture for one window only, or for the lifetime of one gesture only, write?

**Q7. Does a pointer event have a window tier at all?** `ProcessContextMenu` is called by the adapter
from the platform's own context menu message, which is a window-level entry point that bypasses the
path entirely. Is that the only one, or is a window-level pointer tier wanted for things like
"the window is dragging"? The recommendation is no, and the question is worth answering in writing
before someone adds one.

**Q8. Does the inward pass exist for pointer events in practice?** Nothing in the tree needs it today.
A splitter's divider and a split container's drag both resolve to "the hit control", which the path
already delivers, and a modal overlay blocks presses with an `IInputSink` rather than by intercepting
them in the tree. The pass is proposed for symmetry with keys; if nothing implements it after the
first migrations, the honest answer is that mouse has one pass and the document should say so.

**Q9. Where does this sit for a popup's separate tree?** A popup's host has its own `Root`, and the
window's sink forwards into it (`PopupInputSink`). Inside the popup, the path is the popup's path and
the sink is above it; that is coherent. What is not answered is whether a window-level tunnel (a modal
dialog) can intercept a press that landed in a popup's tree - the sink chain is the only thing that
crosses that boundary today, and it carries keys, not pointer events.

**Q10. Can the host's selection press handling move after the tree, or does it have to stay before
it?** Today `ProcessMouseDown` decides whether a press starts, extends or clears the host selection,
and starts the drag, *before* the control under the pointer is told about the press (`UiHost.cs:1519-1555`).
Putting it in the outermost bubble would make it the last thing to happen, which matches the rest of
the host tier - but it would also let a control consume a press that the host would have used to
begin a selection, and it is not obvious which of those the user wants when the press lands on a
selectable label inside a scrolling panel.

## 6. Migration path

The per-control `OnKeyDown` overrides are numerous - 19 files, 22 overrides - and cannot all change
at once. So the layer is introduced underneath them, and each control moves when it is ready.

**D12. The old path keeps working, unchanged, at the target.** The target's `RaiseKeyDown` ->
`OnKeyDown` is still called, with the same args type, in the same place (between tunnel and bubble),
and `e.Handled` from an application handler still implies `DefaultPrevented` at the target. Nothing
that exists today needs to change to keep behaving as it does, which is what makes the steps below
independently shippable.

**D13. Only the target receives the legacy override. Ancestors receive the new interface and nothing
else.** This is the rule that keeps step 1 safe: extending `RaiseKeyDown` to ancestors would make every
existing override fire from controls that were never meant to see the event, and `TabControl`'s
Left/Right cases are the concrete example of what that breaks. A control participates in the bubble by
implementing `IInputObserver`, never by having its `OnKeyDown` called from above.

| # | Step | Scope | Done when |
| --- | --- | --- | --- |
| 1 | The path and the bubble | `InputEventArgs`, `IInputObserver`, a path computed for keys; the bubble pass runs after the target's existing handling; no tunnel yet | A panel that implements `IInputObserver` sees every key its focused child saw, and nothing else in the tree behaves differently |
| 2 | The tunnel | the inward pass, opt-in; `Tab` and the Alt+mnemonic move from host policy into it | Alt+F opens the File menu with a text box focused, and the text box never sees the key |
| 3 | The vocabulary | `Claim()` / `Block()` / `DefaultPrevented` on the args, with the legacy implication at the target (**D2**) | A text box's read-only state is expressed as `Block()` instead of a `Handled` that lies about having acted |
| 4 | The host tier | the selection's Copy reaches Ctrl+C after the tree declined; the context menu is re-expressed through the chain | Ctrl+C copies a three-control selection from the keyboard, and the context menu's dismissal matrix is unchanged |
| 5 | Pointer events | route press, release and move through the same path with the capture override (**D7**-**D9**); merge the wheel's private walk; enter/leave onto the shared helper | A panel implementing `IInputObserver` sees a press on its child; the wheel, the split container and the scrollbar are unchanged |
| 6 | Each control, on its own | move a control's built-in handling to `DefaultPrevented`, delete the dead `Key.Tab` cases, replace the `Host?.ProcessKeyDown(Key.Tab)` workaround with whatever the model provides | The control's behaviour is identical and its override no longer reads `Handled` to decide whether to act |

**D14. A control migrating is a one-line change, and the difference is reviewable.** The mechanical
part is `if (e.Handled) return;` becoming `if (e.DefaultPrevented) return;`. Every other line stays.
That is deliberate: it means a reviewer can check a control's migration by looking for that one line
and asking what sets each flag, rather than re-reading the whole override.

**D15. Text input is not routed in this plan.** `ProcessTextInput` keeps its sinks-then-focused-control
route, and the chain does not carry characters. Character entry is a different stream (composition,
dead keys, multi-character commits), and routing it "the same way" would mean deciding what a
container can do with a committed syllable - a question with no good answer today. What the plan does
require is that a key consumed in the tunnel stops the text that follows, on every backend, which is
Q2.

**D16. A container that owns a key on behalf of its children should migrate to the interface and drop
its override.** Two controls need this immediately: `TabControl`
(whose Tab cases are dead) and `ColorPicker`'s popup fields (whose `Host?.ProcessKeyDown(Key.Tab)` is
a re-entry into the host from inside a key handler). Both are evidence of the missing model, and both
should be the first migrations after the layer exists, so the layer is proved by removing workarounds
rather than by adding features.

## 7. Feature cost

[Rung 1](FEATURE-COST-POLICY.md) - zero cost by construction - for the routing itself: the path, the
passes and the flags live in `UiHost` and in the event args, both of which every application already
retains, and they add no new reachability - the code runs on input the host already receives. The one
retained addition is the event-args base type and the interface, which the host names in its own
signature, so they are kept whether or not an application uses them - the same cost `KeyEventArgs`
already carries, and the cost [FEATURE-COST-POLICY.md](FEATURE-COST-POLICY.md) section 3 describes for
a member on a retained type. Everything behind `IInputObserver` is retained only by the types that
implement it, which is the reason D3 chooses an interface over a virtual on `Control`.

The obligations the policy puts on the implementing pull request:

- report the measured NativeAOT delta on the `Kolvir.Minimal` fixture, per section 8 - the expected
  delta is a handful of bytes for the interface token, not a feature;
- state which rung each step sits on if any step diverges;
- do not put the routing in a feature package. Unlike drag and drop, this is not optional telemetry
  or a rare capability: if the host does not route, nothing can opt in, and putting the seam in a
  package would mean every application has to name it to get a key press.

## 8. Risks

**A routing layer is easy to design and hard to prove.** This is the risk that matters, and the
codebase says so in its own comments: the capture-lost path exists because a capture outliving its
press meant "the window dragged by its own drag region stops scrolling until something else presses
and releases inside the UI" (`UiHost.cs:1594-1619`), which is a bug found on hardware, in a
combination nobody wrote a test for. The equivalent failure mode here is a node that claims an event
in the tunnel in a situation the author did not picture - a menu that stays open, a popup that closes
during the walk, a control removed by a handler - and the symptom is a key that stops doing anything
in one control, on one platform, after a sequence of three actions.

The mitigations are structural rather than aspirational:

- the path is computed once per event and is not mutated during the walk, so a handler that moves the
  focus or closes a popup cannot make the walk visit a node twice or skip one;
- a node that has been detached, disabled or hidden since the path was computed is skipped rather than
  called, which is the same rule `SetFocus` and `MoveFocus` already apply;
- the sink stack is still re-read live, because a sink may remove itself while handling the event
  (`UiHost.FindSinkForKeyDown`'s own remark) - the one place the existing code already pays for
  reentrancy and the new layer must not undo it.

**Double handling during migration.** A control in the middle of step 6 can act on a key twice if its
override runs and its new bubble handler also acts. D13 keeps the two paths disjoint per control, and
the step 6 checklist is "the override no longer reads `Handled`" - but a reviewer should ask for the
control's own test either way.

**A parent that swallows a key is a keyboard trap.** Capture-adjacent machinery makes it easy to
write a container that takes Tab, or Escape, and never gives it back. Nothing in the platform takes a
captured key back, so the design's only defence is that capture is opt-in and named. It is worth
saying in the developer guide that a container capturing a key must have a case in which it does not.

**Ordering changes that look like bugs.** D5 keeps accelerators where they are, which preserves
today's behaviour but means the model does not fix the disabled-item case. Moving them would be a
visible behaviour change on three platforms at once. If a later change does move them, it should be
its own pull request with its own note, not a step in this one.

**Performance.** A path allocation per key press and per pointer move is the kind of cost this
repository measures - `ProcessMouseMove` runs at pointer rate, and the hover chain is two reusable
lists allocated once per host (`_hoverChain`, `_previousHoverChain`, `UiHost.cs:52-53`) for exactly
that reason. The path must be a pooled array per host, like the hover chain, and not a `List<Control>`
allocated per event. Whether an event needs a path at all when no control implements
`IInputObserver` should be a single flag check, not a walk.

**The synchronous `Guard` boundary.** Every host entry point runs inside `Guard`
(`UiHost.cs:1756`), so an exception in a routing node reaches
`Application.AddUnhandledExceptionHandler` rather than unwinding into the platform's message
procedure. A new pass is a new opportunity for a user handler to throw in a place that used to be
outside the tree; the pass must stay inside `Guard`, and a throwing observer must not abort the walk
for the rest of it - the current `Guard` has no per-node recovery, and this layer is where that starts
to matter.

**Testing.** A headless scene can drive `ProcessKeyDown`/`ProcessMouseDown` and assert on what each
node saw, which is the right place for the routing rules - `ControlModelTests`' Tab-order cases and
`ColorPickerTests`' focus-out case are the template. What a headless test cannot prove is the
platform half: that a key consumed in the tunnel stops the composition, that a capture lost to the
system does not deliver a release, that Alt+F reaches the bar on GTK4 where the popup's popover may
hold the focus. Those belong on the real-hardware matrix in
[TESTING-RUNBOOK.md](TESTING-RUNBOOK.md), and the pull request should name the checks it performed
rather than claiming the suite covers it.

## 9. What this document does not decide

Recorded so the next reader does not look for them: the exact member names (`OnInputTunneling` /
`OnInputBubbling` are placeholders), whether `InputEventArgs` is a class or a struct, whether the path
is stored on the host or passed to the passes, whether `IInputObserver` is one interface or two, and
whether step 5 keeps the wheel's `MouseEventArgs.Handled` walk as a special case for one release while
the rest moves. Those are implementation decisions inside the shape, and none of them change the
answers to sections 3 and 4.
