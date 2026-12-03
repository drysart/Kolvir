using System.Runtime.CompilerServices;

namespace Kolvir.Feature.Animations;

/// <summary>
/// Installs the feature on the containers an application creates, without being told about any of them.
/// </summary>
/// <remarks>
/// <para>
/// <b>The gap this closes.</b> The seam in core is a pull: a scroll is offered to the one handler the
/// container holds, and a handler nobody installed means today's snap. The design's other per-control
/// animations attach when the application asks for one - setting a duration, changing a value - but
/// scrolling has a default path that has to animate when the application asked for nothing per control
/// and merely configured a non-zero default. Nothing in core enumerates containers, and the feature
/// cannot either, so something has to find them.
/// </para>
/// <para>
/// <b>What it does.</b> At <see cref="ApplicationPhase.Creating"/> it subscribes to
/// <see cref="UiHost.AddLayoutCompletedHandler"/>, which is process-wide and is raised once per pass per
/// host. On the first completed pass of a host it puts one capture handler on that host's
/// <see cref="UiHost.Root"/> - a control that already keeps a handler pair, so nothing per control is
/// added - and re-anchors it if the root is replaced later. The capture handler runs before any
/// container on the route handles the event. On a wheel turn or a key press it walks up from
/// <see cref="InputEventArgs.Target"/> to the hosts on the path and asks each of them whether it claims
/// that cause; the ones that do get their state and their request handler, and then the container's own
/// handling of the same event raises the request the state answers. So the very first wheel turn glides,
/// on any container, however long after the application started it was created.
/// </para>
/// <para>
/// <b>Why this rather than enumerating.</b> The alternatives were a tree walk on every pass - which
/// costs the whole tree per pass and again per frame of a glide, to find what has not changed - and a
/// static install point in core, which would add a public member and a friend seam to a package that
/// must not grow one for a rung-3 feature. This one is anchored at the input boundary, which is the one
/// place every scroll that has a user behind it already passes through.
/// </para>
/// <para>
/// <b>What it costs.</b> One subscription to a static event per application, one capture handler per
/// host root - the delegate is the bootstrap's, so the per-root cost is one entry in the root's existing
/// handler list - one reference comparison per completed pass per host, and on a wheel or key event a
/// walk up the parent chain with a weak-table lookup per scroll host on it. Nothing is allocated on that
/// walk. A container that is never wheeled or keyed and never asked to animate has no state object and
/// no handler at all, which is the promise the design's section 9 makes about the package's cost.
/// </para>
/// <para>
/// <b>Nothing is installed when the application did not opt in</b>, because this type is registered by
/// <c>AddAnimations()</c> and by nothing else. With the zero duration that same call registers, the
/// bootstrap does install its capture handler - one per window - and finds no duration when a turn
/// arrives, so it attaches nothing and the container snaps. The capture handler is the cost of a feature
/// the application asked for, not of one it did not.
/// </para>
/// <para>
/// <b>Several applications in one process.</b> <see cref="Application"/> is one per process and the
/// tests create several in sequence, so the static layout event is a place a dead application's
/// subscription could observe the next one's host. Two things stop it: the subscription is removed at
/// <see cref="ApplicationPhase.Disposed"/>, and the handler compares
/// <see cref="Application.Current"/> with the application it was created for before doing anything. The
/// defaults it reads are its own application's, so a second application is never left running the first
/// one's values.
/// </para>
/// <para>
/// <b>What it does not reach.</b> The anchor is the host's root, so a control tree in an overlay layer -
/// a popup drawn inside the window rather than given a host of its own - is not on a wheel's route and
/// is not bootstrapped. It can still animate through <c>ScrollToAnimated</c> and friends, which take the
/// control in hand. <see cref="MenuView"/> scrolls through its own offset and is out of scope.
/// </para>
/// </remarks>
internal sealed class ScrollAnimationBootstrap : IApplicationHook
{
    private readonly ScrollAnimationDefaults _defaults;
    private readonly ConditionalWeakTable<UiHost, HostAnchor> _anchors = new();
    private readonly Action<object, InputEventArgs> _onCapture;

    private Application? _application;
    private IDisposable? _layout;

    /// <summary>Creates the bootstrap for one application, over the defaults that application registered.</summary>
    public ScrollAnimationBootstrap(ScrollAnimationDefaults defaults)
    {
        ArgumentNullException.ThrowIfNull(defaults);

        _defaults = defaults;
        _onCapture = OnCapture;
    }

    /// <inheritdoc />
    public void OnPhase(ApplicationPhase phase, Application application)
    {
        ArgumentNullException.ThrowIfNull(application);

        switch (phase)
        {
            case ApplicationPhase.Creating:
                _application = application;
                _layout = UiHost.AddLayoutCompletedHandler(OnLayoutCompleted);
                break;

            case ApplicationPhase.Disposed:
                _layout?.Dispose();
                _layout = null;
                _application = null;
                break;
        }
    }

    /// <summary>
    /// Anchors the capture handler on a host the first time it has a root, and re-anchors it when the
    /// application replaces that root. Runs once per completed pass per host, so it is a reference
    /// comparison in the steady state.
    /// </summary>
    private void OnLayoutCompleted(UiHost host)
    {
        // A subscription that outlived its application must not observe the next one's windows.
        if (_application is null || !ReferenceEquals(Application.Current, _application))
        {
            return;
        }

        if (host.Root is not { } root)
        {
            return;
        }

        if (_anchors.TryGetValue(host, out var anchor))
        {
            anchor.AnchorTo(root);
            return;
        }

        anchor = new HostAnchor(_onCapture);
        anchor.AnchorTo(root);
        _anchors.Add(host, anchor);
    }

    /// <summary>
    /// Runs at the root of the host, before any container on the event's route handles it: finds the
    /// scroll hosts a user scroll is about to ask, and makes sure each of them is listening.
    /// </summary>
    private void OnCapture(object sender, InputEventArgs e)
    {
        if (_application is null || e.Target is not { } target)
        {
            return;
        }

        // The declaration decides whether the walk is worth doing at all: a key on a text box is the
        // caret moving, and a text box claims no keys, so nothing is attached for it.
        ScrollCause cause = e switch
        {
            KeyEventArgs => ScrollCause.Key,
            MouseEventArgs { Delta: not 0f } => ScrollCause.Wheel,
            _ => ScrollCause.None,
        };

        if (cause == ScrollCause.None)
        {
            return;
        }

        for (Control? control = target; control is not null; control = control.Parent)
        {
            if (control is IScrollHost host && (host.UserScrollCauses & cause) != 0)
            {
                ScrollAnimationState.TryAttach(control, _defaults);
            }
        }
    }

    /// <summary>The root control of one host, and the capture handler installed on it.</summary>
    private sealed class HostAnchor
    {
        private readonly Action<object, InputEventArgs> _onCapture;
        private Control? _root;
        private IDisposable? _subscription;

        public HostAnchor(Action<object, InputEventArgs> onCapture) => _onCapture = onCapture;

        /// <summary>Moves the handler from the old root, if any, to <paramref name="root"/>.</summary>
        public void AnchorTo(Control root)
        {
            if (ReferenceEquals(_root, root))
            {
                return;
            }

            _subscription?.Dispose();
            _root = root;
            _subscription = root.AddInputCaptureHandler(_onCapture);
        }
    }
}
