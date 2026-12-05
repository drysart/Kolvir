using System.Text.Json;
using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>
/// Turns a request into the one control it names, by id or by name.
/// </summary>
/// <remarks>
/// <para>
/// <b>An id is the address; a name is the convenience.</b> An id comes from <c>tree</c> and is assigned
/// by the server, kept while the control is alive and never reused, so a script that holds one is
/// talking about one control. A name is what an application that gave its controls names can use
/// without a listing first, and it is matched ordinally because a case-insensitive match would let
/// <c>"Save"</c> find <c>"save"</c> while the script believed it was looking at its own.
/// </para>
/// <para>
/// <b>A name that matches twice is refused rather than resolved.</b> An application may give two
/// controls the same <c>Name</c>, and silently driving the wrong one is the failure a UI test can least
/// afford - the same rule layer 2 applies to window titles.
/// </para>
/// </remarks>
internal static class ControlAddress
{
    /// <summary>
    /// The control <paramref name="request"/> names, and the id it is addressed by.
    /// </summary>
    /// <exception cref="AutomationCommandException">
    /// The request names no control, names one that is not there, or names several by one name.
    /// </exception>
    public static Control Resolve(CommandContext context, JsonElement request, out string id)
    {
        ArgumentNullException.ThrowIfNull(context);

        bool hasId = request.TryGetProperty("control", out JsonElement idElement);
        bool hasName = request.TryGetProperty("controlName", out JsonElement nameElement);

        if (hasId && hasName)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "A request names one control: \"control\" for an id from `tree`, or \"controlName\" for its name, not both.");
        }

        if (hasId)
        {
            if (idElement.ValueKind != JsonValueKind.String || idElement.GetString() is not { Length: > 0 } requested)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    "\"control\" is a control id such as \"c1\", as a string. `tree` reports them.");
            }

            if (!context.Controls.TryGet(requested, out Control? control))
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.UnknownControl,
                    $"The control id \"{requested}\" does not currently name a live control. An id is issued by " +
                    "`tree`, stops working when that control goes away, and is never given to another control - " +
                    "so this one will not start working again. `tree` reports the controls that are there.");
            }

            id = requested;
            return control;
        }

        if (hasName)
        {
            if (nameElement.ValueKind != JsonValueKind.String)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.InvalidRequest,
                    "\"controlName\" is a control name, as a string.");
            }

            string name = nameElement.GetString() ?? string.Empty;
            Control root = Root(context, request);
            List<Control> matches = UiThread.Read(
                context.Application,
                () =>
                {
                    var found = new List<Control>();
                    Collect(root, name, found, depth: 0);
                    return found;
                });

            if (matches.Count == 0)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.UnknownControl,
                    $"No control in this tree is named \"{name}\". `tree` reports the names that are.");
            }

            if (matches.Count > 1)
            {
                throw new AutomationCommandException(
                    AutomationErrorCodes.AmbiguousControl,
                    $"{matches.Count} controls in this tree are named \"{name}\". Address one by its id from `tree`.");
            }

            id = context.Controls.IdOf(matches[0]);
            return matches[0];
        }

        throw new AutomationCommandException(
            AutomationErrorCodes.InvalidRequest,
            "A request names its control with \"control\" (an id from `tree`), or with \"controlName\" and the window to search.");
    }

    /// <summary>
    /// The root a name is searched from: the control tree of the window the request names.
    /// </summary>
    /// <remarks>
    /// A window is required rather than defaulted to "every window", because two windows can each hold
    /// a control of the same name and a search that spans them would answer <c>ambiguous_control</c>
    /// about a control the script never meant. The narrower form is also the cheaper one.
    /// </remarks>
    private static Control Root(CommandContext context, JsonElement request) =>
        TryWindow(context, request, out Window? window)
            ? RootOf(window!)
            : throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "A request that names a control by \"controlName\" must say where to look: \"window\" or \"windowTitle\", or use \"control\" for the id.");

    /// <summary>A control's position in a window: the tree root, which every window has.</summary>
    /// <exception cref="AutomationCommandException">The window has no control tree.</exception>
    public static Control RootOf(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        return window.Host.Root
            ?? throw new AutomationCommandException(
                AutomationErrorCodes.UnknownControl,
                "This window has no control tree: nothing has been put on it.");
    }

    /// <summary>
    /// True when <paramref name="control"/> is in a tree, which is to say that it has a window.
    /// </summary>
    /// <remarks>
    /// <para>
    /// UI-thread only, and the caller marshals. A control removed from its parent has no window: it is
    /// still alive, still addressable by the id a client holds, and still holds its event
    /// subscriptions, but it has no position to report, nothing to focus and no frame to wait for.
    /// </para>
    /// <para>
    /// This is the dividing line the commands share, and they share it deliberately: an id that the
    /// server can still resolve must never be answered <c>unknown_control</c>, because that would be a
    /// lie about an object the server is holding. What a detached control cannot do is answered with
    /// <c>control_detached</c>, and what it can - <c>list</c>, <c>get</c>, and unsubscribing - is
    /// answered normally.
    /// </para>
    /// </remarks>
    public static bool IsAttached(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);

        return control.Window is not null;
    }

    /// <summary>
    /// Refuses a control that is not in a tree, naming what the command needed it for.
    /// </summary>
    /// <exception cref="AutomationCommandException"><see cref="AutomationErrorCodes.ControlDetached"/>.</exception>
    public static void RequireAttached(CommandContext context, Control control, string requirement)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(requirement);

        if (UiThread.Read(context.Application, () => IsAttached(control)))
        {
            return;
        }

        throw new AutomationCommandException(
            AutomationErrorCodes.ControlDetached,
            $"{requirement}, and control \"{context.Controls.IdOf(control)}\" is not in a window's tree at the "
            + "moment - something removed it from its parent. It is still there: `control.props list` and "
            + "`control.props get` answer for it, and its subscriptions keep running. Add it back and it "
            + "answers here too.");
    }

    private static bool TryWindow(CommandContext context, JsonElement request, out Window? window)
    {
        if (request.TryGetProperty("window", out _) || request.TryGetProperty("windowTitle", out _))
        {
            window = WindowAddress.Resolve(context, request, out _);
            return true;
        }

        window = null;
        return false;
    }

    /// <summary>
    /// True when any control in <paramref name="window"/>'s tree carries <paramref name="name"/>.
    /// UI-thread only, and the caller marshals.
    /// </summary>
    /// <remarks>
    /// This is what <c>wait</c> polls for a name it is waiting to appear or to go away: it answers the
    /// existence question without the "exactly one" rule that a resolved address needs, because the
    /// thing being waited for is presence.
    /// </remarks>
    public static bool AnyNamed(Window window, string name)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(name);

        if (window.Host.Root is not { } root)
        {
            return false;
        }

        var found = new List<Control>(1);
        Collect(root, name, found, depth: 0);
        return found.Count > 0;
    }

    private static void Collect(Control control, string name, List<Control> found, int depth)    {
        // A name search is bounded the same way the tree is: a pathological tree must not let one
        // request walk forever. The bound is generous; a real application's tree is a few hundred
        // controls at most.
        if (depth > ControlTree.MaximumDepth || found.Count > 64)
        {
            return;
        }

        if (string.Equals(control.Name, name, StringComparison.Ordinal))
        {
            found.Add(control);
        }

        foreach (Control child in control.Controls)
        {
            Collect(child, name, found, depth + 1);
        }
    }
}

/// <summary>One node of the control tree, copied off the UI thread while it was still legal to read.</summary>
internal sealed record ControlNodeSnapshot
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Type { get; init; }

    /// <summary>The control's rectangle in the window's coordinates.</summary>
    public required SKRect Bounds { get; init; }

    /// <summary>The control's rectangle in its parent's client coordinates, which is what it stores.</summary>
    public required SKRect ParentBounds { get; init; }

    /// <summary>True when this control and every ancestor are visible.</summary>
    public required bool Visible { get; init; }

    /// <summary>True when this control and every ancestor are enabled.</summary>
    public required bool Enabled { get; init; }

    /// <summary>True when this control or an ancestor is inert.</summary>
    public required bool Inert { get; init; }

    /// <summary>How many children the control really has, whether or not they were walked.</summary>
    public required int ChildCount { get; init; }

    public required List<ControlNodeSnapshot> Children { get; init; }
}

/// <summary>Walks a control tree into a bounded snapshot.</summary>
/// <remarks>
/// <para>
/// <b>Bounded twice.</b> A depth parameter caps how far down the walk goes, and a node cap means a
/// pathological tree - a list that lays out ten thousand rows - cannot make one request produce a
/// response large enough to exhaust a client. When either bound stops the walk, the reply says
/// <c>truncated</c>, because a script that believes it has the whole tree and has half of it is worse
/// off than one that knows.
/// </para>
/// <para>
/// Only the control tree is walked. Overlays are a separate layer and <c>window.subwindows</c> already
/// reports them, so including them here would mean inventing a parent for controls that have none.
/// </para>
/// </remarks>
internal static class ControlTree
{
    /// <summary>The deepest walk <c>tree</c> will take, whatever the request asks for.</summary>
    internal const int MaximumDepth = 64;

    /// <summary>The most nodes one <c>tree</c> reply will describe, whatever the request asks for.</summary>
    internal const int MaximumNodes = 2000;

    /// <summary>The depth a request that does not say gets.</summary>
    internal const int DefaultDepth = 3;

    /// <summary>Takes the snapshot. UI-thread only, and the caller marshals.</summary>
    public static ControlNodeSnapshot Take(ControlRegistry registry, Control root, int depth)
    {
        var state = new WalkState(registry, Math.Clamp(depth, 0, MaximumDepth));

        return state.Node(root, level: 0);
    }

    private sealed class WalkState
    {
        private readonly ControlRegistry _registry;
        private readonly int _depth;

        public WalkState(ControlRegistry registry, int depth)
        {
            _registry = registry;
            _depth = depth;
        }

        public int Nodes { get; private set; }

        public bool Truncated { get; private set; }

        public ControlNodeSnapshot Node(Control control, int level)
        {
            Nodes++;

            // The id is assigned before the children are walked, so a tree numbers its own root before
            // anything under it - which is what a reader of the reply expects, and what makes the first
            // `tree` of a window answer `c1` for the window's root.
            string id = _registry.IdOf(control);
            ControlCollection children = control.Controls;
            var walking = new List<ControlNodeSnapshot>(children.Count);

            if (level < _depth && children.Count > 0)
            {
                foreach (Control child in children)
                {
                    if (Nodes >= MaximumNodes)
                    {
                        Truncated = true;
                        break;
                    }

                    walking.Add(Node(child, level + 1));
                }
            }
            else if (children.Count > 0)
            {
                Truncated = true;
            }

            SKPoint position = control.GetPositionInHost();
            SKSize size = control.Size;

            return new ControlNodeSnapshot
            {
                Id = id,
                Name = control.Name ?? string.Empty,
                Type = control.GetType().FullName ?? control.GetType().Name,
                Bounds = new SKRect(position.X, position.Y, position.X + size.Width, position.Y + size.Height),
                ParentBounds = control.Bounds,
                Visible = control.EffectiveVisible,
                Enabled = control.EffectiveEnabled,
                Inert = control.EffectiveInert,
                ChildCount = children.Count,
                Children = walking,
            };
        }
    }
}
