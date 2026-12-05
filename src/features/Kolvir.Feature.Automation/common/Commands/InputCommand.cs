using System.Text.Json;
using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>input</c>: pointer, keyboard and text, addressed to a control or to a window, in either mode.
/// </summary>
/// <remarks>
/// <para>
/// <b><c>virtual</c> synthesizes at the Kolvir level, through the host's own processing entry points.</b>
/// <see cref="UiHost.ProcessMouseMove"/>, <see cref="UiHost.ProcessMouseDown"/>,
/// <see cref="UiHost.ProcessMouseUp"/>, <see cref="UiHost.ProcessMouseLeave"/>,
/// <see cref="UiHost.ProcessMouseWheel"/>, <see cref="UiHost.ProcessContextMenu"/>,
/// <see cref="UiHost.ProcessKeyDown"/>, <see cref="UiHost.ProcessKeyUp"/> and
/// <see cref="UiHost.ProcessTextInput"/> are the same entry points a backend calls when a real device
/// sends something, so hover, focus, pointer capture, the drag threshold, selection and popups all
/// behave exactly as they do for a person - and nothing has to be on screen, visible or focused.
/// Writing a second dispatch path here would be a second set of rules to keep in step, which is the
/// one thing this layer must not do.
/// </para>
/// <para>
/// <b><c>native</c> goes through the operating system.</b> On Windows that is <c>SendInput</c> for the
/// pointer, the keys and the text, so the window manager, the focus chain and the platform's hotkey
/// handling all see what a person would produce. It needs a desktop, a visible window and the
/// platform's permission to synthesize input, and <see cref="IPlatformInput"/> is where the difference
/// lives.
/// </para>
/// <para>
/// <b>Units, exactly.</b> <c>x</c>, <c>y</c>, <c>to</c> and <c>delta</c> are in <em>logical</em> pixels
/// of what the request names: the window's client area, or the named control's own client area. In both
/// modes the same point is what the request means, so a script does not have to convert between them -
/// and the native reply reports the physical screen point it came to, so the conversion is visible
/// rather than assumed. Nothing in a request is ever in physical pixels.
/// </para>
/// <para>
/// <b>A click is a move, a press and a release, in both modes.</b> That is what a person's click is, and
/// it is why hover state is right afterwards. A press on its own would land on the right control and
/// leave the window's <c>hovered</c> disagreeing with it, which is the divergence D3 asks this layer to
/// avoid creating accidentally.
/// </para>
/// </remarks>
internal static class InputCommand
{
    internal const string Name = "input";

    internal const string Move = "move";
    internal const string Click = "click";
    internal const string DoubleClick = "doubleClick";
    internal const string Drag = "drag";
    internal const string Wheel = "wheel";
    internal const string KeyDown = "keyDown";
    internal const string KeyUp = "keyUp";
    internal const string Text = "text";
    internal const string Leave = "leave";
    internal const string ContextMenu = "contextMenu";

    /// <summary>
    /// How many intermediate positions a drag is issued at, between the press and the release.
    /// </summary>
    /// <remarks>
    /// More than one, because a control that tracks the pointer is entitled to see motion rather than a
    /// jump - a scrollbar thumb that only sees its final position cannot be told apart from one that was
    /// never dragged - and few enough that the tree is not walked twenty times for one gesture.
    /// </remarks>
    private const int DragSteps = 4;

    /// <summary>The key names <c>input</c> accepts, matched case-insensitively.</summary>
    /// <remarks>
    /// <para>
    /// The <see cref="Key"/> member names - <c>Tab</c>, <c>Enter</c>, <c>Left</c>, <c>A</c>, <c>D0</c> -
    /// built here rather than enumerated, because enumerating a type's members is the one thing this
    /// feature never does. Case is not part of a key: <c>a</c> and <c>A</c> are the same physical key and
    /// Shift is a modifier, which is why the comparison ignores case where every other name in this
    /// protocol does not.
    /// </para>
    /// <para>
    /// The letters and the digits are filled in by arithmetic over the enum's own order, so the table
    /// cannot drift from the type. The named keys are written out, because their order is a choice.
    /// </para>
    /// </remarks>
    private static readonly Dictionary<string, Key> Keys = CreateKeys();

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        string action = ReadAction(request);
        AutomationInputMode mode = InputModes.Read(context, request);

        // Refused before anything is touched, and before the window is even resolved: a request this
        // build cannot perform has no business reaching a window at all. Two refusals, in that order:
        // "this platform has no native path" first, then "it has one and this process may not use it".
        InputModes.Require(mode, Name);
        InputModes.RequireFacility(mode, Name, PlatformInput.Current.Availability.Input, "input");

        Window window = Resolve(context, request, out Control? control, out string? controlId);

        var gesture = new Gesture(
            Action: action,
            Mode: mode,
            Button: ReadButton(request),
            Modifiers: ReadModifiers(request),
            Key: action is KeyDown or KeyUp ? ReadKey(request) : Key.None,
            Text: action == Text ? ReadText(request) : string.Empty,
            Delta: action == Wheel ? ReadDelta(request) : 0f,
            Point: NeedsPoint(action) ? ReadPoint(request) : null,
            To: action == Drag ? ReadTo(request) : null);

        // Everything that reads or mutates a window, a control or a host happens here, on the UI
        // thread, and the frame wait happens outside it: a wait inside the UI thread would be a
        // deadlock against the thread that has to paint the frame being waited for.
        Outcome outcome = UiThread.Read(context.Application, () => Run(context, gesture, window, control));

        long frame;
        bool settled;
        bool forced = false;

        try
        {
            // The settle is FrameSync's, not this command's, so "the frame it settled at" means one thing
            // for input, for a property write and for `sync` - including the forced path, which renders a
            // window the platform will not paint instead of waiting out a timeout. That is what makes a
            // click on a minimised window settle rather than hang.
            //
            // `force: false` on purpose: a visible window paints its own response to an input, and asking
            // for a render there would report a tree the compositor is about to draw anyway rather than
            // the frame that was actually presented.
            frame = FrameSync.Settle(context, FrameSync.Timeout(context, request), force: false, out forced);
            settled = true;
        }
        catch (AutomationCommandException ex) when (ex.Code == AutomationErrorCodes.SyncTimeout)
        {
            // The input was delivered and the screen never followed. That is an observation rather
            // than a failure of the input: a key nothing handles paints nothing, and reporting
            // sync_timeout would make a script believe its input did not arrive. A window that could
            // not paint at all never reaches this, because FrameSync renders it above.
            frame = context.Frames.Count;
            settled = false;
        }

        context.Modes.Record(window, mode);
        MixedState desync = context.Modes.Of(window);

        result.WriteStartObject();
        result.WriteString("action", action);
        result.WriteString("mode", ProtocolText.ModeName(mode));
        result.WriteString("window", context.Windows.IdOf(window));

        if (controlId is not null)
        {
            result.WriteString("control", controlId);
        }

        if (outcome.HasPoint)
        {
            // The host-space point, in logical pixels: what the request named, resolved. A control's
            // centre is what an unaddressed click lands on, which is why this is worth reporting.
            result.WriteStartObject("point");
            result.WriteNumber("x", outcome.Point.X);
            result.WriteNumber("y", outcome.Point.Y);
            result.WriteEndObject();
        }

        if (outcome.HasTo)
        {
            result.WriteStartObject("to");
            result.WriteNumber("x", outcome.To.X);
            result.WriteNumber("y", outcome.To.Y);
            result.WriteEndObject();
        }

        if (outcome.Screen is { } screen)
        {
            // Physical screen pixels. The only number in the protocol in this unit, and named for it,
            // because the physical-versus-logical confusion is the defect this layer is most likely to
            // produce and a script can check this against its own arithmetic.
            result.WriteStartObject("screen");
            result.WriteNumber("x", screen.X);
            result.WriteNumber("y", screen.Y);
            result.WriteEndObject();
        }

        if (action == Wheel)
        {
            result.WriteNumber("delta", outcome.Delta);
        }

        if (action == Text)
        {
            result.WriteNumber("characters", gesture.Text.Length);
        }

        if (action is KeyDown or KeyUp)
        {
            result.WriteString("key", gesture.Key.ToString());
        }

        if (outcome.Handled is { } handled)
        {
            result.WriteBoolean("handled", handled);
        }

        result.WriteNumber("frame", frame);
        result.WriteBoolean("settled", settled);

        // A forced settle is a render rather than a paint, and a client that cannot tell the two apart
        // cannot tell a run that happened on screen from one that did not. The same two fields `sync`
        // and `control.props set` report, so one shape covers all three.
        if (forced)
        {
            result.WriteBoolean("painted", true);
            result.WriteBoolean("forced", true);
        }

        desync.Write(result, "desync");
        result.WriteEndObject();
    }

    /// <summary>Performs the gesture and reports where it went. UI-thread only.</summary>
    private static Outcome Run(
        CommandContext context,
        Gesture gesture,
        Window window,
        Control? control)
    {
        if (window.IsClosed)
        {
            throw WindowAddress.Closed(context.Windows.IdOf(window));
        }

        UiHost host = control is null
            ? window.Host
            : control.Host
              ?? throw new AutomationCommandException(
                  AutomationErrorCodes.UnknownControl,
                  $"The control \"{control.Name}\" is not attached to a host, so nothing would receive "
                  + "input aimed at it.");

        (SKPoint point, SKPoint to) = Geometry(gesture, control);
        bool pointer = NeedsPoint(gesture.Action);

        return gesture.Mode == AutomationInputMode.Native
            ? RunNative(gesture, window, control, point, to, pointer)
            : RunVirtual(gesture, host, point, to, pointer);
    }

    /// <summary>
    /// Where the gesture lands, in the host's coordinates, and where a drag ends.
    /// </summary>
    /// <remarks>
    /// A point the request gives is in the named control's own client space, or in the window's client
    /// space when it named a window - which for a window's own host are the same space, so the two
    /// cases differ only by <see cref="Control.ClientToHost"/>, which is also what applies the zoom of
    /// every container above the control. A request that gives no point lands on the control's centre.
    /// </remarks>
    private static (SKPoint Point, SKPoint To) Geometry(Gesture gesture, Control? control)
    {
        if (!NeedsPoint(gesture.Action))
        {
            return (default, default);
        }

        SKPoint point = gesture.Point is { } given
            ? ToHost(given, control)
            : Centre(control);

        SKPoint to = gesture.To is { } end ? ToHost(end, control) : default;

        return (point, to);
    }

    /// <summary>True for the gestures that happen at a position.</summary>
    private static bool NeedsPoint(string action) =>
        action is Move or Click or DoubleClick or Drag or Wheel or ContextMenu;

    private static SKPoint ToHost(SKPoint point, Control? control) =>
        control is null ? point : control.ClientToHost(point);

    private static SKPoint Centre(Control? control)
    {
        if (control is null)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "A pointer action addressed to a window needs \"x\" and \"y\" - the window's client area "
                + "has no centre a click can be assumed to mean. Address a control instead to have one "
                + "resolved for you.");
        }

        SKPoint origin = control.GetPositionInHost();
        SKSize size = control.Size;
        float scale = control.EffectiveScaleMultiplier;

        return new SKPoint(
            origin.X + (size.Width * scale / 2f),
            origin.Y + (size.Height * scale / 2f));
    }

    private static Outcome RunVirtual(Gesture gesture, UiHost host, SKPoint point, SKPoint to, bool pointer)
    {
        bool? handled = null;

        // Every pointer action moves first. A person's click and wheel turn happen where the pointer
        // already is, and the host's hover chain is only right if the move that put it there happened.
        if (pointer)
        {
            host.ProcessMouseMove(point);
        }

        switch (gesture.Action)
        {
            case Move:
                break;

            case Click:
                PressAndRelease(host, point, gesture, count: 1);
                break;

            case DoubleClick:
                PressAndRelease(host, point, gesture, count: 2);
                break;

            case Drag:
                host.ProcessMouseDown(point, gesture.Button, gesture.Modifiers, clickCount: 1);

                for (int step = 1; step <= DragSteps; step++)
                {
                    float fraction = (float)step / DragSteps;
                    host.ProcessMouseMove(new SKPoint(
                        point.X + ((to.X - point.X) * fraction),
                        point.Y + ((to.Y - point.Y) * fraction)));
                }

                host.ProcessMouseUp(to, gesture.Button, gesture.Modifiers);
                break;

            case Wheel:
                handled = host.ProcessMouseWheel(point, gesture.Delta, gesture.Modifiers);
                break;

            case ContextMenu:
                handled = host.ProcessContextMenu(point);
                break;

            case Leave:
                host.ProcessMouseLeave();
                break;

            case KeyDown:
                handled = host.ProcessKeyDown(gesture.Key, gesture.Modifiers, isRepeat: false);
                break;

            case KeyUp:
                host.ProcessKeyUp(gesture.Key, gesture.Modifiers);
                break;

            case Text:
                host.ProcessTextInput(gesture.Text);
                break;

            default:
                // Unreachable: ReadAction admits only the ten names above.
                throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    $"\"{gesture.Action}\" is not an input this build performs.");
        }

        return new Outcome(point, to, Screen: null, Handled: handled, HasPoint: pointer, HasTo: gesture.WantsTo, Delta: gesture.Delta);
    }

    private static void PressAndRelease(UiHost host, SKPoint point, Gesture gesture, int count)
    {
        // The count is the platform's own way of saying "the second press of a double click": a real
        // backend passes 2 from WM_LBUTTONDBLCLK, so passing 2 here is the same event rather than an
        // approximation of it.
        host.ProcessMouseDown(point, gesture.Button, gesture.Modifiers, count);
        host.ProcessMouseUp(point, gesture.Button, gesture.Modifiers);
    }

    private static Outcome RunNative(
        Gesture gesture,
        Window window,
        Control? control,
        SKPoint point,
        SKPoint to,
        bool pointer)
    {
        IPlatformInput platform = PlatformInput.Current;

        if (control is not null && !ReferenceEquals(control.Host, window.Host))
        {
            // A control in a popup lives in the popup's own host, whose origin inside the window is not
            // part of the public surface. Guessing it would put a real click somewhere else entirely,
            // which is worse than saying so.
            throw new AutomationCommandException(
                AutomationErrorCodes.NativeUnavailable,
                $"The control \"{control.Name}\" is in a popup, whose position inside the window is not "
                + "part of the public API, so this build cannot turn its coordinates into a screen "
                + "point. Send \"mode\":\"virtual\" - it addresses the popup's own host and needs no "
                + "conversion.");
        }

        NativeScreenPoint? screen = pointer ? platform.MovePointer(window, point) : null;
        bool? handled = null;
        float delta = gesture.Delta;

        switch (gesture.Action)
        {
            case Move:
                break;

            case Click:
                platform.Button(gesture.Button, down: true);
                platform.Button(gesture.Button, down: false);
                break;

            case DoubleClick:
                // Two pairs rather than a count: the platform decides what a double click is from the
                // timing, which is exactly the difference between a real input and a synthesized one.
                platform.Button(gesture.Button, down: true);
                platform.Button(gesture.Button, down: false);
                platform.Button(gesture.Button, down: true);
                platform.Button(gesture.Button, down: false);
                break;

            case Drag:
                platform.Button(gesture.Button, down: true);

                for (int step = 1; step <= DragSteps; step++)
                {
                    float fraction = (float)step / DragSteps;
                    platform.MovePointer(window, new SKPoint(
                        point.X + ((to.X - point.X) * fraction),
                        point.Y + ((to.Y - point.Y) * fraction)));
                }

                platform.Button(gesture.Button, down: false);
                break;

            case Wheel:
                float detents = MathF.Round(gesture.Delta / UiHost.WheelPixelsPerDetent);

                // The platform carries whole notches, so a delta that is not a multiple of one is
                // delivered as the nearest whole number of them. The reply reports what was delivered
                // rather than what was asked for, because those are the pixels that moved.
                delta = detents * UiHost.WheelPixelsPerDetent;
                platform.Wheel(detents);
                break;

            case ContextMenu:
                platform.Button(MouseButtons.Right, down: true);
                platform.Button(MouseButtons.Right, down: false);
                break;

            case Leave:
                // One pixel outside the client area is what makes the platform raise WM_MOUSELEAVE; a
                // virtual leave calls the host's own handler instead.
                screen = platform.MovePointer(window, new SKPoint(-1f, -1f));
                break;

            case KeyDown:
                platform.KeyEvent(gesture.Key, gesture.Modifiers, down: true);
                break;

            case KeyUp:
                platform.KeyEvent(gesture.Key, gesture.Modifiers, down: false);
                break;

            case Text:
                platform.Text(gesture.Text);
                break;

            default:
                throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    $"\"{gesture.Action}\" is not an input this build performs.");
        }

        return new Outcome(point, to, screen, handled, HasPoint: pointer, HasTo: gesture.WantsTo, Delta: delta);
    }

    /// <summary>The window and, when the request named one, the control it named.</summary>
    private static Window Resolve(
        CommandContext context,
        JsonElement request,
        out Control? control,
        out string? controlId)
    {
        control = null;
        controlId = null;

        if (request.TryGetProperty("control", out _) || request.TryGetProperty("controlName", out _))
        {
            control = ControlAddress.Resolve(context, request, out string id);
            controlId = id;

            return control.Window
                ?? throw new AutomationCommandException(
                    AutomationErrorCodes.UnknownControl,
                    $"The control \"{control.Name}\" is not in a window, so there is nowhere to send input.");
        }

        return WindowAddress.Resolve(context, request, out _);
    }

    private static string ReadAction(JsonElement request)
    {
        if (!request.TryGetProperty("action", out JsonElement element)
            || element.ValueKind != JsonValueKind.String
            || element.GetString() is not { Length: > 0 } action)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"action\" is the input to perform: move, click, doubleClick, drag, wheel, keyDown, "
                + "keyUp, text, leave or contextMenu.");
        }

        return action switch
        {
            Move or Click or DoubleClick or Drag or Wheel or KeyDown or KeyUp or Text or Leave
                or ContextMenu => action,
            _ => throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                $"\"{action}\" is not an input this build performs. It performs move, click, doubleClick, "
                + "drag, wheel, keyDown, keyUp, text, leave and contextMenu."),
        };
    }

    private static MouseButtons ReadButton(JsonElement request)
    {
        if (!request.TryGetProperty("button", out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return MouseButtons.Left;
        }

        string? button = element.ValueKind == JsonValueKind.String ? element.GetString() : null;

        return button?.ToLowerInvariant() switch
        {
            "left" => MouseButtons.Left,
            "right" => MouseButtons.Right,
            "middle" => MouseButtons.Middle,
            _ => throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"button\" is \"left\", \"right\" or \"middle\"."),
        };
    }

    /// <summary>
    /// The modifiers a key action is sent with, as a set: <c>"Control"</c>, <c>"Control,Shift"</c>.
    /// </summary>
    /// <remarks>
    /// Separators are all accepted because every client invents one; the names are the protocol's, and
    /// they are the ones the <c>control</c> event notifications already report. In <c>virtual</c> they
    /// are the event's own modifier field; in <c>native</c> they are keys that are really pressed and
    /// released around the key, because that is what an application reading <c>GetKeyState</c> sees.
    /// </remarks>
    private static Modifiers ReadModifiers(JsonElement request)
    {
        if (!request.TryGetProperty("modifiers", out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return Modifiers.None;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"modifiers\" is a string naming the modifiers held: \"Control\", \"Shift\", \"Alt\", "
                + "or several separated by commas.");
        }

        Modifiers modifiers = Modifiers.None;

        foreach (string part in (element.GetString() ?? string.Empty)
                 .Split([',', '|', '+'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            modifiers |= part.ToLowerInvariant() switch
            {
                "none" => Modifiers.None,
                "shift" => Modifiers.Shift,
                "control" or "ctrl" => Modifiers.Control,
                "alt" or "option" => Modifiers.Alt,
                _ => throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    $"\"{part}\" is not a modifier. It is \"Control\", \"Shift\" or \"Alt\", or several "
                    + "separated by commas."),
            };
        }

        return modifiers;
    }

    private static Key ReadKey(JsonElement request)
    {
        if (!request.TryGetProperty("key", out JsonElement element)
            || element.ValueKind != JsonValueKind.String
            || element.GetString() is not { Length: > 0 } name)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"key\" names the key, as one of the names a `Key` value has: \"A\", \"D5\", \"Tab\", "
                + "\"Enter\", \"Space\", \"Escape\", \"Backspace\", \"Delete\", \"Left\", \"Right\", "
                + "\"Up\", \"Down\", \"Home\", \"End\", \"PageUp\", \"PageDown\".");
        }

        return Keys.TryGetValue(name, out Key key)
            ? key
            : throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                $"\"{name}\" is not a key this build knows. It knows the letters A to Z, the digits D0 to "
                + "D9, and Tab, Enter, Space, Escape, Backspace, Delete, Left, Right, Up, Down, Home, "
                + "End, PageUp and PageDown.");
    }

    private static string ReadText(JsonElement request)
    {
        if (!request.TryGetProperty("text", out JsonElement element) || element.ValueKind != JsonValueKind.String)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"text\" is the characters to type, as a string.");
        }

        return element.GetString() ?? string.Empty;
    }

    /// <summary>
    /// The point the request gives, in the space of what it names, or null when it gives none.
    /// </summary>
    /// <remarks>
    /// Half a point is refused rather than completed: <c>x</c> without <c>y</c> is a typo, and a click
    /// that quietly landed on the axis the script forgot to write is a worse answer than an error.
    /// </remarks>
    private static SKPoint? ReadPoint(JsonElement request)
    {
        bool hasX = request.TryGetProperty("x", out JsonElement x);
        bool hasY = request.TryGetProperty("y", out JsonElement y);

        if (!hasX && !hasY)
        {
            return null;
        }

        if (!hasX || !hasY)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"x\" and \"y\" are a point together, in logical pixels of what the request names. "
                + "Give both, or neither to use a control's centre.");
        }

        return new SKPoint(Coordinate(x, "x"), Coordinate(y, "y"));
    }

    /// <summary>Where a drag ends: <c>"to":{"x":…,"y":…}</c>, in the same space as the start.</summary>
    private static SKPoint ReadTo(JsonElement request)
    {
        if (!request.TryGetProperty("to", out JsonElement element) || element.ValueKind != JsonValueKind.Object)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "A drag needs \"to\": {\"x\":…,\"y\":…}, the point it ends at, in the same space as the "
                + "point it starts from.");
        }

        if (!element.TryGetProperty("x", out JsonElement x) || !element.TryGetProperty("y", out JsonElement y))
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"to\" carries \"x\" and \"y\", in logical pixels of what the request names.");
        }

        return new SKPoint(Coordinate(x, "to.x"), Coordinate(y, "to.y"));
    }

    private static float Coordinate(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Number
            || !element.TryGetSingle(out float value)
            || !float.IsFinite(value))
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                $"\"{name}\" is a number in logical pixels.");
        }

        return value;
    }

    private static float ReadDelta(JsonElement request)
    {
        if (!request.TryGetProperty("delta", out JsonElement element)
            || element.ValueKind != JsonValueKind.Number
            || !element.TryGetSingle(out float delta)
            || !float.IsFinite(delta)
            || delta == 0f)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"delta\" is how far to scroll, in logical pixels, and is not zero: positive scrolls "
                + "toward the start of the content.");
        }

        return delta;
    }

    private static Dictionary<string, Key> CreateKeys()
    {
        var keys = new Dictionary<string, Key>(StringComparer.OrdinalIgnoreCase)
        {
            ["Tab"] = Key.Tab,
            ["Enter"] = Key.Enter,
            ["Space"] = Key.Space,
            ["Escape"] = Key.Escape,
            ["Backspace"] = Key.Backspace,
            ["Delete"] = Key.Delete,
            ["Left"] = Key.Left,
            ["Right"] = Key.Right,
            ["Up"] = Key.Up,
            ["Down"] = Key.Down,
            ["Home"] = Key.Home,
            ["End"] = Key.End,
            ["PageUp"] = Key.PageUp,
            ["PageDown"] = Key.PageDown,
        };

        // The letters and the digits are their own names, in the enum's own order, so this cannot drift
        // from `Key` the way a written-out table would.
        for (int i = 0; i < 26; i++)
        {
            keys[((char)('A' + i)).ToString()] = (Key)((int)Key.A + i);
        }

        for (int i = 0; i < 10; i++)
        {
            keys["D" + i] = (Key)((int)Key.D0 + i);
        }

        return keys;
    }

    /// <summary>One parsed <c>input</c> request, before it is resolved against a window.</summary>
    /// <remarks>
    /// <c>Point</c> and <c>To</c> are in the space of what the request named - a control's client
    /// pixels or a window's - and are null when the action has no position or the request gave none.
    /// </remarks>
    private readonly record struct Gesture(
        string Action,
        AutomationInputMode Mode,
        MouseButtons Button,
        Modifiers Modifiers,
        Key Key,
        string Text,
        float Delta,
        SKPoint? Point,
        SKPoint? To)
    {
        /// <summary>True for a drag, which is the only gesture with two positions.</summary>
        public bool WantsTo => Action == Drag;
    }

    /// <summary>What the gesture produced, on the UI thread.</summary>
    /// <param name="Point">Where it landed, in the host's logical client coordinates.</param>
    /// <param name="To">Where a drag ended, in the same unit.</param>
    /// <param name="Screen">The physical screen point, for a native pointer action.</param>
    /// <param name="Handled">The host's own answer, for the actions that return one.</param>
    /// <param name="HasPoint">Whether <paramref name="Point"/> means anything.</param>
    /// <param name="HasTo">Whether <paramref name="To"/> means anything.</param>
    /// <param name="Delta">The wheel distance actually delivered, in logical pixels.</param>
    private readonly record struct Outcome(
        SKPoint Point,
        SKPoint To,
        NativeScreenPoint? Screen,
        bool? Handled,
        bool HasPoint,
        bool HasTo,
        float Delta);
}
