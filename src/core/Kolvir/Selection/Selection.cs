using System.Text;

namespace Kolvir;

/// <summary>
/// The selection of an <see cref="UiHost"/>. A selection is a pair of
/// <see cref="SelectionPosition"/> values - an anchor (where the press happened) and a
/// focus (where the pointer is now) - which is normalised into one
/// <see cref="SelectionRange"/> per control it touches. Because the ranges are derived
/// from a depth-first walk of the control tree, a single selection can start inside one
/// control, cover whole controls in between and end inside another.
/// </summary>
public sealed class Selection
{
    private Action<object>? _changed;
    private readonly UiHost _host;
    private readonly List<Control> _order = new();
    private readonly List<SelectionRange> _ranges = new();

    // The controls the last mutation covered, remembered before it replaced _ranges: the damage a
    // change causes is the old area and the new one, and the old ranges are gone by the time
    // NotifyChanged can look at them.
    private readonly List<Control> _touchedBefore = new();
    private SelectionPosition _anchor;
    private SelectionPosition _focus;

    internal Selection(UiHost host) => _host = host;

    /// <summary>Adds a handler that runs after the selection changed. The controls it touched are repainted before it is raised.</summary>
    public IDisposable AddChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _changed += handler;
        return new HandlerToken<Action<object>>(RemoveChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddChangedHandler"/> added.</summary>
    public void RemoveChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _changed -= handler;
    }

    /// <summary>Where the drag started.</summary>
    public SelectionPosition Anchor => _anchor;

    /// <summary>Where the pointer is now; the end that moves during a drag.</summary>
    public SelectionPosition Focus => _focus;

    /// <summary>True when no control is selected.</summary>
    public bool IsEmpty => _ranges.Count == 0;

    /// <summary>The selected slice of every control the selection touches, in visual order.</summary>
    public IReadOnlyList<SelectionRange> Ranges => _ranges;

    /// <summary>Returns the selected slice of <paramref name="control"/>, or an empty range.</summary>
    public SelectionRange RangeOf(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);

        for (int i = 0; i < _ranges.Count; i++)
        {
            if (ReferenceEquals(_ranges[i].Control, control))
            {
                return _ranges[i];
            }
        }

        return default;
    }

    /// <summary>True when at least part of <paramref name="control"/> is selected.</summary>
    public bool Contains(Control control) => !RangeOf(control).IsEmpty;

    /// <summary>
    /// The text the selection contributes to the clipboard: each control's own contribution, in
    /// visual order. Inline contributions concatenate with no separator; a block contribution is
    /// separated from its adjacent selected controls by <paramref name="separator"/>, with a single
    /// separator between two adjacent blocks.
    /// </summary>
    public string GetText(string separator = "\n")
    {
        if (_ranges.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        Control? previous = null;
        foreach (var range in _ranges)
        {
            var control = range.Control!;
            var piece = control.GetSelectionText(range.Start, range.Length);
            if (piece.Length == 0)
            {
                continue;
            }

            if (builder.Length > 0 && IsSeparated(previous!, control))
            {
                builder.Append(separator);
            }

            builder.Append(piece);
            previous = control;
        }

        return builder.ToString();
    }

    /// <summary>
    /// The selection as an HTML fragment: each control's own markup for its slice, in visual
    /// order, with the same block separation as <see cref="GetText"/>. Controls that have no
    /// markup of their own contribute their text, escaped.
    /// </summary>
    public string GetHtml(string separator = "\n")
    {
        if (_ranges.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        Control? previous = null;
        foreach (var range in _ranges)
        {
            var control = range.Control!;
            var piece = control.GetSelectionHtml(range.Start, range.Length);
            if (string.IsNullOrEmpty(piece))
            {
                piece = Html.Escape(control.GetSelectionText(range.Start, range.Length));
            }

            if (piece.Length == 0)
            {
                continue;
            }

            if (builder.Length > 0 && IsSeparated(previous!, control))
            {
                builder.Append(Html.Escape(separator));
            }

            builder.Append(piece);
            previous = control;
        }

        return builder.ToString();
    }

    private static bool IsSeparated(Control previous, Control current) =>
        previous.IsBlockSelection || current.IsBlockSelection;

    /// <summary>Clears the selection.</summary>
    public void Clear()
    {
        if (_anchor.IsEmpty && _focus.IsEmpty && _ranges.Count == 0)
        {
            return;
        }

        CaptureTouched();

        _anchor = default;
        _focus = default;
        _ranges.Clear();
        NotifyChanged();
    }

    /// <summary>Starts a selection at <paramref name="anchor"/>.</summary>
    internal void Begin(SelectionPosition anchor) => Begin(anchor, anchor);

    /// <summary>Starts a selection that already spans <paramref name="anchor"/> to <paramref name="focus"/>.</summary>
    internal void Begin(SelectionPosition anchor, SelectionPosition focus)
    {
        _anchor = anchor;
        _focus = focus;
        Rebuild();
    }

    /// <summary>Moves the moving end of the selection.</summary>
    internal void SetFocus(SelectionPosition focus)
    {
        if (_focus.Equals(focus))
        {
            return;
        }

        _focus = focus;
        Rebuild();
    }

    /// <summary>
    /// Recomputes the ranges after a control's content changed, so offsets never point past
    /// the end of the content.
    /// </summary>
    internal void Refresh()
    {
        if (!_anchor.IsEmpty || !_focus.IsEmpty)
        {
            Rebuild();
        }
    }

    private void Rebuild()
    {
        CaptureTouched();
        _ranges.Clear();

        if (_anchor.IsEmpty || _focus.IsEmpty)
        {
            NotifyChanged();
            return;
        }

        BuildOrder(_host.Root);

        float start = ToAbsolute(_anchor);
        float end = ToAbsolute(_focus);
        if (start > end)
        {
            (start, end) = (end, start);
        }

        float baseOffset = 0f;
        foreach (var control in _order)
        {
            int units = control.SelectionUnitCount;

            if (!control.IsPartialSelection)
            {
                // A whole control is in or out as a whole, and it joins the selection as soon as
                // the selection reaches into it from either side. Touching an edge is not enough,
                // so a drag that stops exactly on the boundary leaves the control unselected.
                if (start < baseOffset + units && end > baseOffset)
                {
                    _ranges.Add(new SelectionRange(control, 0, units));
                }
            }
            else
            {
                // A unit is included once the selection covers its middle, so the ends snap to the
                // nearest unit boundary and a press that does not move selects nothing.
                int from = (int)MathF.Round(MathF.Max(start, baseOffset) - baseOffset, MidpointRounding.AwayFromZero);
                int to = (int)MathF.Round(MathF.Min(end, baseOffset + units) - baseOffset, MidpointRounding.AwayFromZero);
                if (to > from)
                {
                    _ranges.Add(new SelectionRange(control, from, to - from));
                }
            }

            baseOffset += units;
        }

        NotifyChanged();
    }

    /// <summary>Collects the selectable controls in visual order (depth first, z-order aware).</summary>
    private void BuildOrder(Control? control)
    {
        _order.Clear();
        CollectOrder(control);
    }

    private void CollectOrder(Control? control)
    {
        if (control is null || !control.Visible || control.EffectiveInert)
        {
            return;
        }

        if (control.SelectionUnitCount > 0)
        {
            // A selectable control is selected as a unit, so its children are not separate
            // participants - that also keeps ranges from overlapping.
            _order.Add(control);
            return;
        }

        if (!control.HasChildren)
        {
            return;
        }

        foreach (var child in control.Controls)
        {
            CollectOrder(child);
        }
    }

    private float ToAbsolute(SelectionPosition position)
    {
        float offset = 0f;
        foreach (var control in _order)
        {
            if (ReferenceEquals(control, position.Control))
            {
                return offset + Math.Clamp(position.Offset, 0f, control.SelectionUnitCount);
            }

            offset += control.SelectionUnitCount;
        }

        // The control is no longer part of the tree (or is not selectable); clamp to the end.
        return offset;
    }

    private void NotifyChanged()
    {
        DamageTouched();
        _changed?.Invoke(this);
    }

    /// <summary>
    /// Remembers the controls the selection covers, before a mutation replaces the ranges.
    /// </summary>
    /// <remarks>
    /// A control appears once however many slices it contributes, and the ordering is irrelevant:
    /// this is a set of surfaces to repaint, not the selection itself.
    /// </remarks>
    private void CaptureTouched()
    {
        _touchedBefore.Clear();

        foreach (var range in _ranges)
        {
            if (range.Control is { } control && !_touchedBefore.Contains(control))
            {
                _touchedBefore.Add(control);
            }
        }
    }

    /// <summary>
    /// Repaints every control this change touched: the ones it covered before and the ones it
    /// covers now.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A control paints its own selection highlight inside its own client rectangle, so repainting
    /// the whole control is what is both sufficient and correct - the control is the thing that
    /// knows which part of itself changed. There is no host-wide overlay to keep in step, which is
    /// why this does not have to be the whole surface.
    /// </para>
    /// <para>
    /// Old and new both matter: a selection that shrank has to repaint the area it left, exactly
    /// the way a control that moved repaints where it used to be.
    /// </para>
    /// </remarks>
    private void DamageTouched()
    {
        bool damaged = true;

        foreach (var control in _touchedBefore)
        {
            damaged &= TryDamage(control);
        }

        foreach (var range in _ranges)
        {
            if (range.Control is { } control && !_touchedBefore.Contains(control))
            {
                damaged &= TryDamage(control);
            }
        }

        // Cleared before the handlers run, so a handler that changes the selection again gets its
        // own before-set rather than this one's leftovers.
        _touchedBefore.Clear();

        if (!damaged)
        {
            // Correct-and-slow beats local-and-stale: see TryDamage.
            _host.Invalidate();
        }
    }

    /// <summary>
    /// Repaints one control, or reports that the request cannot reach this host's surface.
    /// </summary>
    /// <remarks>
    /// A control that was detached, hidden or moved to another window since the change began
    /// cannot turn a repaint request into damage: the request travels up a parent chain that no
    /// longer arrives at this surface, is clipped away by a container that stopped showing its
    /// content, or lands on a different one. The pixels it would have covered would be left
    /// showing the old highlight, so the caller answers that with a whole-surface repaint instead.
    /// The check is the same reachability the focus and selection walks use, so a control that is
    /// on screen right now always takes the local path.
    /// </remarks>
    private bool TryDamage(Control control)
    {
        if (!ReferenceEquals(control.Host, _host) || !control.IsReachable)
        {
            return false;
        }

        // A selection change cannot alter any measurement - the highlight is drawn inside the
        // control - so the repaint must not drop the remembered size the way Invalidate() does.
        control.InvalidatePaintOnly();
        return true;
    }
}
