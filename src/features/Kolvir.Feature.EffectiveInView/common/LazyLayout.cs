using SkiaSharp;

namespace Kolvir.Feature.InView;

/// <summary>
/// A layout wrapper for a single child that keeps that child out of layout and painting until the
/// wrapper is first genuinely on screen.
/// </summary>
/// <remarks>
/// <para>
/// While the wrapper is lazy it measures as <see cref="SpeculativeSize"/> and does not measure,
/// arrange or paint <see cref="Child"/>. The wrapper itself is still an ordinary control in the
/// tree, so the container above it can place it, scroll it and clip it like anything else. Once the
/// wrapper's <c>EffectiveInView</c> becomes true - after a
/// completed layout pass shows some of the wrapper's speculative rectangle surviving its ancestors'
/// clips and any controls painted over it - the child is made live: the wrapper measures as the
/// child's own measurement, arranges the child into its content area and paints it. That transition
/// happens once; a wrapper that scrolls out of view again stays live and keeps laying out and
/// painting its child.
/// </para>
/// <para>
/// The speculative size is what gives the wrapper its rectangle before the child exists to say how
/// big it is. A non-empty speculative size is therefore what lets a lazy wrapper in an auto-sized
/// container become effective-in-view in the first place. The size is ignored once the child is
/// live.
/// </para>
/// <para>
/// The child is an ordinary child in <see cref="Control.Controls"/>, so host attachment, inherited
/// appearance, enabled/visible state and disposal all follow the tree. It is skipped by measure,
/// layout, painting, hit testing and the Tab order until the wrapper becomes live.
/// </para>
/// </remarks>
public class LazyLayout : Control
{
    private Control? _child;
    private SKSize _speculativeSize;
    private bool _live;
    private bool _enteringLive;
    private bool _proactive;
    private bool _laidOutLive;
    private IDisposable? _observation;
    private Action<object>? _becomingLive;
    private Action<object>? _becameLive;

    /// <summary>Creates an empty lazy wrapper with no child and an empty speculative size.</summary>
    public LazyLayout()
    {
        _observation = EffectiveInViewState.AddObservedHandler(this, OnObserved);
    }

    /// <summary>Creates a lazy wrapper around <paramref name="child"/>.</summary>
    /// <param name="child">The control to defer until the wrapper is first in view.</param>
    /// <exception cref="ArgumentNullException"><paramref name="child"/> is null.</exception>
    public LazyLayout(Control child)
        : this()
    {
        ArgumentNullException.ThrowIfNull(child);
        Child = child;
    }

    /// <summary>Creates a lazy wrapper around <paramref name="child"/> with a speculative size.</summary>
    /// <param name="child">The control to defer until the wrapper is first in view.</param>
    /// <param name="speculativeSize">The size the wrapper reports until it becomes live.</param>
    /// <exception cref="ArgumentNullException"><paramref name="child"/> is null.</exception>
    public LazyLayout(Control child, SKSize speculativeSize)
        : this(child)
    {
        SpeculativeSize = speculativeSize;
    }

    /// <summary>
    /// The single control the wrapper defers and then hosts, or null when there is none.
    /// Assigning it parents the control here; assigning a control that is already in another tree
    /// throws.
    /// </summary>
    /// <remarks>
    /// On a virtual-DOM node this is a property slot: assign a node for any control and the
    /// reconciler creates the control, applies the node to it and assigns it here. The wrapper takes
    /// care of adding it to its own <see cref="Control.Controls"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The assigned control already has a parent other than this wrapper.
    /// </exception>
    public Control? Child
    {
        get => _child;
        set
        {
            if (ReferenceEquals(_child, value))
            {
                return;
            }

            if (value is not null && value.Parent is { } parent && !ReferenceEquals(parent, this))
            {
                throw new InvalidOperationException("The child control is already in a control tree.");
            }

            var previous = _child;

            // Set the field before touching the collection, so the add/remove notifications do not
            // mistake the assignment for an external change.
            _child = value;

            if (previous is not null)
            {
                Controls.Remove(previous);
            }

            if (value is not null && !Controls.Contains(value))
            {
                Controls.Add(value);
            }

            InvalidateMeasure();

            if (_live)
            {
                Invalidate();
                RequestLayout();
            }
        }
    }

    /// <summary>
    /// The size the wrapper measures as until it has become effective-in-view. Defaults to empty.
    /// </summary>
    /// <remarks>
    /// Negative values are read as zero. A non-empty value is what gives a lazy wrapper room to be
    /// seen while its child is unmeasured; once the child is live the property is ignored and the
    /// wrapper measures as the child does. Assigning it while lazy asks for the layout pass that
    /// applies the new size.
    /// </remarks>
    public SKSize SpeculativeSize
    {
        get => _speculativeSize;
        set
        {
            var normalized = new SKSize(MathF.Max(0f, value.Width), MathF.Max(0f, value.Height));

            if (_speculativeSize.Equals(normalized))
            {
                return;
            }

            _speculativeSize = normalized;

            if (!_live)
            {
                InvalidateMeasure();
                Invalidate();
                RequestLayout();
            }
        }
    }

    /// <summary>
    /// True once the wrapper has been effective-in-view and its child is being measured, arranged
    /// and painted. Once true it never becomes false again.
    /// </summary>
    public bool IsLive => _live;

    /// <summary>
    /// Adds a handler that runs just before the wrapper becomes live, while
    /// <see cref="IsLive"/> is still false and its child is still deferred.
    /// </summary>
    /// <remarks>
    /// The event is raised once, whichever path makes the wrapper live: effective-in-view layout
    /// or a proactive idle pass. Handlers run in registration order. Throwing from a handler leaves
    /// the wrapper lazy and propagates the exception through the normal layout or idle fault path.
    /// </remarks>
    public IDisposable AddBecomingLiveHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _becomingLive += handler;
        return new HandlerToken<Action<object>>(RemoveBecomingLiveHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddBecomingLiveHandler"/> added.</summary>
    public void RemoveBecomingLiveHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _becomingLive -= handler;
    }

    /// <summary>
    /// Adds a handler that runs once the wrapper has become live, when <see cref="IsLive"/> is
    /// true and its observation has been released.
    /// </summary>
    /// <remarks>
    /// The wrapper has invalidated its measure and paint by the time this runs, so its child is
    /// included in the next measure pass; on the proactive path the layout request follows once
    /// this event returns. Handlers run in registration order and the event fires at most once per
    /// wrapper.
    /// </remarks>
    public IDisposable AddBecameLiveHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _becameLive += handler;
        return new HandlerToken<Action<object>>(RemoveBecameLiveHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddBecameLiveHandler"/> added.</summary>
    public void RemoveBecameLiveHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _becameLive -= handler;
    }

    /// <summary>
    /// When true, this wrapper asks to become live in the background, one wrapper at a time, while
    /// the application is idle. Defaults to false, so an application that does not opt in keeps the
    /// exact behavior of bringing a wrapper live only when it is effective-in-view.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The proactive path never replaces the in-view one: a wrapper that comes into view is still
    /// made live synchronously during the normal layout pass, and only wrappers that have not yet
    /// become live are picked up by idle passes. Each idle pass makes at most one wrapper live and
    /// asks for the layout frame that applies its real size, so the cost is spread across frames
    /// instead of paid in one pass.
    /// </para>
    /// <para>
    /// Wrappers are considered in control-tree order, skipping hidden subtrees and the deferred
    /// contents of a wrapper that is not live yet. Once live, or when the property is cleared or
    /// the wrapper is disposed, it leaves the idle queue.
    /// </para>
    /// </remarks>
    public bool ProactiveLayout
    {
        get => _proactive;
        set
        {
            if (_proactive == value)
            {
                return;
            }

            _proactive = value;

            if (value && !_live)
            {
                LazyLayoutProactiveManager.Register(this);
            }
            else
            {
                LazyLayoutProactiveManager.Unregister(this);
            }
        }
    }

    /// <summary>A lazy wrapper shows nothing inside it until its child is live.</summary>
    protected internal override bool IsContentReachable => _live;

    /// <summary>
    /// Keeps the child out of the tree's own passes until the wrapper is live, so an auto length or
    /// a font change cannot measure or lay the child out behind the wrapper's back.
    /// </summary>
    /// <param name="child">The child about to be laid out.</param>
    internal override bool DefersChild(Control child) => !_live;

    /// <inheritdoc/>
    protected override SKSize MeasureContent(SKSize availableSize)
    {
        if (!_live && !MaybeBecomeLive())
        {
            if (_proactive)
            {
                LazyLayoutProactiveManager.NoteAttached(this);
            }

            return _speculativeSize;
        }

        return MeasureChild(availableSize);
    }

    /// <inheritdoc/>
    protected override void OnLayout()
    {
        if (!_live && !MaybeBecomeLive())
        {
            if (_proactive)
            {
                LazyLayoutProactiveManager.NoteAttached(this);
            }

            return;
        }

        _laidOutLive = true;

        if (_child is { Visible: true } child)
        {
            var content = ContentRect;
            var margin = child.Margin;

            child.SetArrangedBounds(new SKRect(
                content.Left + margin.Left,
                content.Top + margin.Top,
                MathF.Max(content.Left + margin.Left, content.Right - margin.Right),
                MathF.Max(content.Top + margin.Top, content.Bottom - margin.Bottom)));
        }
    }

    /// <inheritdoc/>
    protected override void OnPaintBackground(SKCanvas canvas, SKRect rect)
    {
        // The pass that draws this frame is also a settled layout to read from: a wrapper added or
        // revealed after the last layout notification still becomes live before its children paint.
        if (!_live && Host is not null && EffectiveInViewState.Read(this))
        {
            OnObserved(this);
        }

        base.OnPaintBackground(canvas, rect);
    }

    /// <inheritdoc/>
    protected override void RenderChildren(SKCanvas canvas)
    {
        if (_live)
        {
            base.RenderChildren(canvas);
        }
    }

    /// <inheritdoc/>
    protected override Control? HitTestChildren(SKPoint local) =>
        _live ? base.HitTestChildren(local) : null;

    /// <inheritdoc/>
    internal override void OnChildVisibleChanged(Control child)
    {
        if (_live && ReferenceEquals(_child, child))
        {
            InvalidateMeasure();
            RequestLayout();
        }

        base.OnChildVisibleChanged(child);
    }

    /// <inheritdoc/>
    internal override void OnControlAdded(Control control)
    {
        if (_child is null)
        {
            _child = control;
            InvalidateMeasure();

            if (_live)
            {
                RequestLayout();
            }
        }

        base.OnControlAdded(control);
    }

    /// <inheritdoc/>
    internal override void OnControlRemoved(Control control)
    {
        if (ReferenceEquals(_child, control))
        {
            _child = null;
            InvalidateMeasure();

            if (_live)
            {
                RequestLayout();
            }
        }

        base.OnControlRemoved(control);
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            LazyLayoutProactiveManager.Unregister(this);
            _observation?.Dispose();
            _observation = null;
            _child = null;
        }

        base.Dispose(disposing);
    }

    private SKSize MeasureChild(SKSize availableSize)
    {
        if (_child is not { Visible: true } child)
        {
            return SKSize.Empty;
        }

        var margin = child.Margin;
        var measured = child.Measure(new SKSize(
            MathF.Max(0f, availableSize.Width - margin.Horizontal),
            MathF.Max(0f, availableSize.Height - margin.Vertical)));

        return new SKSize(measured.Width + margin.Horizontal, measured.Height + margin.Vertical);
    }

    private bool MaybeBecomeLive()
    {
        if (_live)
        {
            return true;
        }

        if (!EffectiveInViewState.IsPendingObserved(this))
        {
            return false;
        }

        BecomeLive();
        return true;
    }

    private static void OnObserved(object sender)
    {
        if (sender is not LazyLayout layout || layout._live)
        {
            return;
        }

        layout.BecomeLive();
        layout.Host?.PerformLayout();

        // A container that does not measure or arrange this control (a free child that was given its
        // own bounds, say) will not have laid its child out during the pass above.
        if (!layout._laidOutLive)
        {
            layout.PerformLayout();
        }
    }

    /// <summary>
    /// Makes this wrapper live from an idle pass. The normal in-view path keeps its synchronous
    /// layout; this one only changes state, invalidates, and requests the frame that will lay the
    /// child out, so the idle callback returns quickly.
    /// </summary>
    internal bool BecomeLiveProactively()
    {
        if (_live || !_proactive)
        {
            return false;
        }

        BecomeLive();
        RequestLayout();
        return true;
    }

    private void BecomeLive()
    {
        if (_live || _enteringLive)
        {
            return;
        }

        _enteringLive = true;

        try
        {
            _becomingLive?.Invoke(this);

            if (_live)
            {
                return;
            }

            _live = true;

            LazyLayoutProactiveManager.Unregister(this);
            _observation?.Dispose();
            _observation = null;

            InvalidateMeasure();
            Invalidate();

            _becameLive?.Invoke(this);
        }
        finally
        {
            _enteringLive = false;
        }
    }
}
