namespace Kolvir;

/// <summary>
/// The theme assigned on one control, and the one its ancestors answer, cached until the tree
/// changes: the storage a control needs to implement <see cref="IHasScrollbarTheme"/>.
/// </summary>
/// <remarks>
/// <para>
/// It is a small struct held by each implementing control rather than a pair of fields on
/// <see cref="Control"/>, for the reason <see cref="IHasScrollbarTheme"/> is an interface at all:
/// most controls never carry a scrollbar and should not pay for one.
/// </para>
/// <para>
/// The cached half is what the parent chain answered, and it is dropped by
/// <see cref="Control.InvalidateAppearanceTree"/> through each implementer's
/// <c>OnAppearanceChanged</c> - the same seam the inherited colours use. That covers the case a
/// naive cache gets wrong: an ancestor assigned a theme after a descendant had already read its
/// effective value.
/// </para>
/// </remarks>
internal struct ScrollbarThemeState
{
    private Union<ScrollbarTheme, InheritedValue> _assigned;
    // What the ancestors answered. Null is "not resolved yet", which is enough of a flag because a
    // resolved answer is never null.
    private ScrollbarTheme? _inherited;

    /// <summary>A state with nothing assigned, which means "take the nearest ancestor's".</summary>
    public ScrollbarThemeState() => _assigned = PropertyValue.Inherited;

    /// <summary>A state with nothing assigned, for a control's field initialiser.</summary>
    /// <value>A state that still inherits.</value>
    public static ScrollbarThemeState Inherited => new();

    /// <summary>
    /// The value assigned on the owning control, which is the form a descendant reads when it walks
    /// the tree and the form an application sees when it reads the property back.
    /// </summary>
    public Union<ScrollbarTheme, InheritedValue> Assigned
    {
        get => _assigned;

        // What the cache holds describes the chain rather than the assignment, so an assignment does
        // not have to drop it. Dropping it anyway keeps a caller that assigns without also
        // invalidating the tree from being one stale read away from a bug, and assigning is not a
        // warm path.
        set
        {
            _assigned = value;
            _inherited = null;
        }
    }

    /// <summary>
    /// Resolves the theme the owning control paints with: its own, else what the nearest implementer
    /// above it resolves to, else the window's, else <see cref="ScrollbarTheme.Default"/>.
    /// </summary>
    /// <param name="owner">The control this state belongs to.</param>
    /// <returns>The theme to paint with. Never null.</returns>
    /// <exception cref="InvalidOperationException">
    /// <see cref="Assigned"/> was set to <c>default</c>, so it holds no case.
    /// </exception>
    public ScrollbarTheme Resolve(Control owner)
    {
        _assigned.ThrowIfUnspecified();

        if (_assigned.TryGetValue<ScrollbarTheme>(out var own))
        {
            return own;
        }

        return _inherited ??= AnswerFromAncestors(owner);
    }

    /// <summary>
    /// Drops what the parent chain answered. Called when an ancestor's assignment or this control's
    /// parent may have changed.
    /// </summary>
    public void Forget() => _inherited = null;

    /// <summary>
    /// Resolves a theme from where <paramref name="control"/> sits, without caching: the same answer
    /// <see cref="Resolve"/> gives a control whose own value is inherited.
    /// </summary>
    /// <param name="control">The control whose position in the tree decides the answer.</param>
    /// <returns>The nearest ancestor's theme, else the window's, else <see cref="ScrollbarTheme.Default"/>.</returns>
    /// <remarks>
    /// A bar reads through this on every paint instead of caching: it is parented to the container
    /// that owns it but is not one of that container's <see cref="Control.Controls"/>, because the
    /// container positions it itself, so the appearance invalidation that walks the control tree
    /// never reaches it. Reading the container's cached answer is the same cost as holding one of
    /// its own and cannot go stale.
    /// </remarks>
    public static ScrollbarTheme AnswerFromAncestors(Control control)
    {
        // The nearest implementer's own effective value already accounts for everything above it,
        // so one answer is enough and the walk does not repeat what has already been resolved.
        for (var ancestor = control.Parent; ancestor is not null; ancestor = ancestor.Parent)
        {
            if (ancestor is IHasScrollbarTheme themed)
            {
                return themed.EffectiveScrollbarTheme;
            }
        }

        return control.Host?.WindowHost.Window is { } window
            ? window.EffectiveScrollbarTheme
            : ScrollbarTheme.Default;
    }
}
