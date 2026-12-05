using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>
/// What a command needs to know about a window, copied off the UI thread while it is still legal to
/// read.
/// </summary>
/// <remarks>
/// <para>
/// Every command in this layer snapshots first and writes JSON afterwards. The alternative - writing
/// JSON from inside the marshalled read - would keep the UI thread busy for the length of a socket
/// write and would make a failure halfway through a response a failure on the UI thread. A snapshot
/// is a few dozen bytes of value types and strings, so copying it costs nothing.
/// </para>
/// <para>
/// The size fields are the window's own, in logical pixels: <see cref="ClientSize"/> is what the
/// application asked for, <see cref="MinimumClientSize"/> and <see cref="MaximumClientSize"/> are the
/// drag limits. A backend with no maximum reports infinity, which is <c>null</c> on the wire because
/// JSON has no infinity to write and "no limit" is what a script actually wants to know.
/// </para>
/// </remarks>
internal sealed record WindowSnapshot
{
    public required string Id { get; init; }
    public required string Title { get; init; }

    /// <summary>The display state, as the protocol spells it.</summary>
    public required string State { get; init; }

    /// <summary>True once the window is really on screen, false for one that is only registered.</summary>
    public required bool Shown { get; init; }

    public required bool Resizable { get; init; }

    public required bool TopMost { get; init; }

    public required bool HasMenuBar { get; init; }

    /// <summary>True when this window owns at least one other open window.</summary>
    public required bool OwnsWindows { get; init; }

    /// <summary>The id of the window that owns this one, or null.</summary>
    public string? OwnerId { get; init; }

    public required float ScaleFactor { get; init; }

    public required SKSize ClientSize { get; init; }

    public required SKPoint Location { get; init; }

    public required SKSize MinimumClientSize { get; init; }

    public required SKSize MaximumClientSize { get; init; }

    /// <summary>
    /// The windows every listing and every relationship walk is computed from: the application's, less
    /// the ones that have closed.
    /// </summary>
    /// <remarks>
    /// A close asked for while the UI thread is painting finishes its teardown on the next loop turn,
    /// so a window that has already answered <c>{"closed":true}</c> can still be registered for a
    /// moment. The protocol's view of it is settled from the answer, not from the application's
    /// bookkeeping: it is not listed, it is nobody's owner and nobody's child, and its id does not
    /// resolve. Filtering here rather than in each command is what keeps those three statements true
    /// together.
    /// </remarks>
    public static List<Window> Live(IReadOnlyList<Window> windows)
    {
        ArgumentNullException.ThrowIfNull(windows);

        var live = new List<Window>(windows.Count);

        foreach (Window window in windows)
        {
            if (!window.IsClosed)
            {
                live.Add(window);
            }
        }

        return live;
    }

    /// <summary>
    /// Takes the snapshot of <paramref name="window"/>. UI-thread only, and the caller marshals.
    /// </summary>
    /// <param name="registry">The ids, which are also assigned here the first time a window is seen.</param>
    /// <param name="window">The window to describe.</param>
    /// <param name="windows">
    /// Every open window, so that "owns a window" is answered from one list rather than by asking
    /// each window in turn.
    /// </param>
    public static WindowSnapshot Take(
        WindowRegistry registry,
        Window window,
        IReadOnlyList<Window> windows)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(windows);

        bool owns = false;

        foreach (Window candidate in windows)
        {
            if (!ReferenceEquals(candidate, window) && ReferenceEquals(candidate.Owner, window))
            {
                owns = true;
                break;
            }
        }

        return new WindowSnapshot
        {
            Id = registry.IdOf(window),
            Title = window.Title,
            State = WindowText.StateName(window.State),
            Shown = window.IsShown,
            Resizable = window.Resizable,
            TopMost = window.TopMost,
            HasMenuBar = window.MenuBar is not null,
            OwnsWindows = owns,
            OwnerId = window.Owner is { IsClosed: false } owner ? registry.IdOf(owner) : null,
            ScaleFactor = window.ScaleFactor,
            ClientSize = window.ClientSize,
            Location = window.Location,
            MinimumClientSize = window.MinimumClientSize,
            MaximumClientSize = window.MaximumClientSize,
        };
    }
}

/// <summary>
/// A control, named the way layer 2 can name one: its id, its name and its type.
/// </summary>
/// <remarks>
/// <b>This is deliberately not a description.</b> Layering a property catalog over a control is
/// layer 3's job, generated from the control's real surface; inventing a smaller one here would
/// freeze a shape before the layer that has to live with it decides what it is. What a script can
/// rely on in this layer is the identity - enough to ask layer 3 about this control - and nothing
/// more.
/// </remarks>
internal sealed record ControlReference
{
    public required string Name { get; init; }

    public string? Id { get; init; }

    public required string Type { get; init; }

    /// <summary>The descriptor for <paramref name="control"/>, or null when there is none.</summary>
    public static ControlReference? Take(Control? control) =>
        control is null
            ? null
            : new ControlReference
            {
                Name = control.Name,
                Id = control.Id,
                Type = control.GetType().FullName ?? control.GetType().Name,
            };
}

/// <summary>
/// The menu bar's live state, which is what a client is asking about when it asks "is a menu open".
/// </summary>
/// <remarks>
/// The drop-down itself is a <see cref="Popup"/>, and a popup is painted in the host's overlay
/// layer, so "open" here is the bar's own record of which title has a drop-down showing. A bar the
/// platform draws (macOS) is not a <see cref="MenuBarView"/> at all and reports
/// <see cref="Open"/> as null: the application cannot ask AppKit which menu is down, and saying
/// "closed" would be inventing an answer.
/// </remarks>
internal sealed record MenuBarState
{
    public required string Presentation { get; init; }

    /// <summary><c>window</c>, <c>application</c> or <c>none</c>: whose bar this window shows.</summary>
    public required string Owner { get; init; }

    public bool? Open { get; init; }

    public int? OpenIndex { get; init; }

    /// <summary>Reads the state. UI-thread only, and the caller marshals.</summary>
    public static MenuBarState Take(Application application, Window window)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(window);

        string owner = window.MenuBar is not null
            ? "window"
            : application.Options.MenuBar is not null
                ? "application"
                : "none";

        // A MenuBarView is the library's own bar, drawn inside the window; it is the only bar whose
        // open menu the application can see. The system bar on macOS has no such object.
        MenuBarView? view = window.Host.MenuBar;

        return new MenuBarState
        {
            Presentation = WindowText.PresentationName(application.Options.MenuPresentation),
            Owner = owner,
            Open = view?.IsMenuOpen,
            OpenIndex = view is { IsMenuOpen: true } ? view.OpenIndex : null,
        };
    }
}

/// <summary>
/// One control painted above the tree in a window: a popup, a menu drop-down, a tooltip, or an
/// overlay a page added itself.
/// </summary>
/// <remarks>
/// <see cref="UiHost.Overlays"/> is the whole of what the public surface offers here, and it does not
/// say which kind each control is: a <see cref="Popup"/>, a tooltip bubble and a page's own dimming
/// overlay all arrive as controls in that list. The layer reports them as what they are rather than
/// inferring a taxonomy the library does not have.
/// </remarks>
internal sealed record OverlaySnapshot
{
    public required int Index { get; init; }

    public required string Name { get; init; }

    public string? Id { get; init; }

    public required string Type { get; init; }

    public required SKRect Bounds { get; init; }

    /// <summary>Reads the overlay layer. UI-thread only, and the caller marshals.</summary>
    public static List<OverlaySnapshot> Take(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        IReadOnlyList<Control> overlays = window.Host.Overlays;
        var snapshots = new List<OverlaySnapshot>(overlays.Count);

        for (int index = 0; index < overlays.Count; index++)
        {
            Control overlay = overlays[index];
            snapshots.Add(new OverlaySnapshot
            {
                Index = index,
                Name = overlay.Name,
                Id = overlay.Id,
                Type = overlay.GetType().FullName ?? overlay.GetType().Name,
                Bounds = overlay.Bounds,
            });
        }

        return snapshots;
    }
}

/// <summary>
/// A window that some other window shows on top of itself: an owned window, and whatever that one
/// owns in turn.
/// </summary>
/// <remarks>
/// Nesting is the point. A dialog owned by a dialog is two levels of ownership and a script has to
/// be able to say so; a flat list would make the second dialog indistinguishable from the first.
/// <see cref="Children"/> is that recursion, and a window that owns nothing carries an empty list.
/// </remarks>
internal sealed record OwnedWindowSnapshot
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public required bool Shown { get; init; }

    public required int OverlayCount { get; init; }

    public required List<OwnedWindowSnapshot> Children { get; init; }

    /// <summary>
    /// Walks the owned windows of <paramref name="window"/>, and of the windows they own.
    /// UI-thread only, and the caller marshals.
    /// </summary>
    /// <param name="registry">The ids.</param>
    /// <param name="window">The window to describe.</param>
    /// <param name="windows">Every open window, which is where the children are found.</param>
    public static List<OwnedWindowSnapshot> Take(
        WindowRegistry registry,
        Window window,
        IReadOnlyList<Window> windows)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(windows);

        // Ownership cannot normally cycle - a window refuses to own itself, and the API has no other
        // guard - so a two-window cycle set up by hand would recurse for ever. The visited set costs
        // one hash lookup per window and turns that into a finite answer.
        return Take(registry, window, windows, new HashSet<Window>(ReferenceEqualityComparer.Instance) { window });
    }

    private static List<OwnedWindowSnapshot> Take(
        WindowRegistry registry,
        Window window,
        IReadOnlyList<Window> windows,
        HashSet<Window> visited)
    {
        var children = new List<OwnedWindowSnapshot>();

        foreach (Window candidate in windows)
        {
            if (!ReferenceEquals(candidate.Owner, window) || !visited.Add(candidate))
            {
                continue;
            }

            children.Add(new OwnedWindowSnapshot
            {
                Id = registry.IdOf(candidate),
                Title = candidate.Title,
                Shown = candidate.IsShown,
                OverlayCount = candidate.Host.Overlays.Count,
                Children = Take(registry, candidate, windows, visited),
            });
        }

        return children;
    }
}

/// <summary>The spellings the protocol uses for the window layer's enums.</summary>
internal static class WindowText
{
    public static string StateName(WindowState state) => state switch
    {
        WindowState.Minimized => "minimized",
        WindowState.Maximized => "maximized",
        WindowState.FullScreen => "fullscreen",
        _ => "normal",
    };

    public static string ChromeName(WindowChrome chrome) =>
        chrome == WindowChrome.Borderless ? "borderless" : "system";

    public static string CaptionButtonsName(CaptionButtons buttons) =>
        buttons == CaptionButtons.Platform ? "platform" : "none";

    public static string PresentationName(MenuPresentation presentation) =>
        presentation.UsesNativeMenus() ? "native" : "kolvir";
}
