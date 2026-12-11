using SkiaSharp;

namespace Kolvir;

/// <summary>
/// A page of an <see cref="TabControl"/>: a panel whose <see cref="Control.Text"/> is the
/// caption on its tab, unless <see cref="TitleControl"/> is set. It paints no frame of its own,
/// because the tab control draws the surface the page sits on.
/// </summary>
public class TabPage : Panel
{
    private Control? _titleControl;

    /// <summary>Creates an empty page with no frame and a 10-pixel gutter.</summary>
    public TabPage()
    {
        Padding = new Thickness(10f);
    }

    /// <summary>Creates a page whose tab caption is <paramref name="text"/>.</summary>
    public TabPage(string text)
        : this()
    {
        Text = text;
    }

    /// <summary>
    /// The control shown in this page's tab header in place of the <see cref="Control.Text"/>
    /// caption, or null to use the caption. The tab sizes to the control's measured size, clamped
    /// to the same minimum and maximum as a caption. The control is arranged over the tab by the
    /// tab control rather than taking part in the page's own layout, so although it is parented
    /// here (events from it bubble through the page to the tab control) it is excluded from the
    /// page's layout, rendering and hit testing of its body.
    /// </summary>
    /// <remarks>
    /// Assigning a control parents it to this page (removing it from any previous parent) and
    /// unparents the control it replaces. The tab control re-measures the strip whenever the
    /// title control is assigned or its subtree invalidates.
    /// </remarks>
    public Control? TitleControl
    {
        get => _titleControl;
        set
        {
            if (ReferenceEquals(_titleControl, value))
            {
                return;
            }

            if (_titleControl is { } previous)
            {
                Controls.Remove(previous);
            }

            _titleControl = value;

            if (value is not null)
            {
                Controls.Add(value);
            }

            TitleControlChanged?.Invoke();
        }
    }

    /// <summary>Raised after <see cref="TitleControl"/> is assigned a different control.</summary>
    internal event Action? TitleControlChanged;

    /// <inheritdoc />
    protected override bool ExcludedFromLayout(Control child) => ReferenceEquals(child, _titleControl);
}
