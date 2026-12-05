using SkiaSharp;

namespace Kolvir;

/// <summary>
/// Everything about how a <see cref="ScrollBar"/> is painted, as one immutable value: the colours
/// of its buttons, arrows, track and thumb in every interaction state, and whether the arrow
/// buttons exist at all.
/// </summary>
/// <remarks>
/// <para>
/// Every colour is a <see cref="Union{SKColor, ThemeColor}"/> that may be left unset. An unset
/// colour means "the built-in colour for that part in that state", so a theme can override one
/// thing - <c>ScrollbarTheme.Default with { ThumbColor = SKColors.HotPink }</c> - and inherit
/// everything else, including the disabled appearance and a later palette swap.
/// </para>
/// <para>
/// This is a sealed record rather than the library's usual <c>readonly record struct</c>. A struct's
/// default value bypasses the initialiser for <see cref="ShowArrows"/>, so
/// <c>default(ScrollbarTheme)</c> would silently remove the arrow buttons. "No theme was assigned"
/// is therefore a separate case of the property that holds one - <see cref="InheritedValue"/>, which
/// an application spells <see cref="PropertyValue.Inherited"/> - rather than the absence of this
/// type, and the built-in appearance is <see cref="Default"/>. The type itself is assigned once per
/// control and handed to the paint calls rather than copied into each of them.
/// </para>
/// </remarks>
public sealed record ScrollbarTheme
{
    /// <summary>
    /// A theme with every colour unset and the arrow buttons shown: the rendering the control ships
    /// with. Use it as the base of a <c>with</c> expression.
    /// </summary>
    public static ScrollbarTheme Default { get; } = new();

    /// <summary>
    /// Whether the two arrow buttons are part of the bar. Defaults to true.
    /// </summary>
    /// <remarks>
    /// False removes the buttons rather than merely hiding the paint: they take no input and the
    /// track grows into the space they would have occupied, so there is no dead end on the bar.
    /// The keyboard still steps the value with the arrow keys, because those are not buttons.
    /// </remarks>
    public bool ShowArrows { get; init; } = true;

    /// <summary>Fill of the track between the buttons. Unset means the built-in track colour.</summary>
    public Union<SKColor, ThemeColor>? TrackColor { get; init; }

    /// <summary>Fill of the track while the pointer is over it. Unset means the built-in hover colour.</summary>
    public Union<SKColor, ThemeColor>? TrackHoverColor { get; init; }

    /// <summary>Fill of the track while it is held down. Unset means the built-in pressed colour.</summary>
    public Union<SKColor, ThemeColor>? TrackPressedColor { get; init; }

    /// <summary>Fill of the track while the bar cannot be used. Unset means the built-in disabled colour.</summary>
    public Union<SKColor, ThemeColor>? TrackDisabledColor { get; init; }

    /// <summary>Fill of the arrow buttons at rest. Unset means the built-in button colour.</summary>
    public Union<SKColor, ThemeColor>? ButtonColor { get; init; }

    /// <summary>Fill of an arrow button under the pointer. Unset means the built-in hover colour.</summary>
    public Union<SKColor, ThemeColor>? ButtonHoverColor { get; init; }

    /// <summary>Fill of an arrow button held down. Unset means the built-in pressed colour.</summary>
    public Union<SKColor, ThemeColor>? ButtonPressedColor { get; init; }

    /// <summary>Fill of an arrow button while the bar cannot be used. Unset means the built-in disabled colour.</summary>
    public Union<SKColor, ThemeColor>? ButtonDisabledColor { get; init; }

    /// <summary>Colour of the arrow glyphs at rest. Unset means the built-in arrow colour.</summary>
    public Union<SKColor, ThemeColor>? ArrowColor { get; init; }

    /// <summary>Colour of an arrow glyph under its button. Unset means the built-in hover colour.</summary>
    public Union<SKColor, ThemeColor>? ArrowHoverColor { get; init; }

    /// <summary>Colour of an arrow glyph while its button is held down. Unset means the built-in pressed colour.</summary>
    public Union<SKColor, ThemeColor>? ArrowPressedColor { get; init; }

    /// <summary>Colour of the arrow glyphs while the bar cannot be used. Unset means the built-in disabled colour.</summary>
    public Union<SKColor, ThemeColor>? ArrowDisabledColor { get; init; }

    /// <summary>Fill of the thumb at rest. Unset means the built-in thumb colour.</summary>
    public Union<SKColor, ThemeColor>? ThumbColor { get; init; }

    /// <summary>Fill of the thumb under the pointer. Unset means the built-in hover colour.</summary>
    public Union<SKColor, ThemeColor>? ThumbHoverColor { get; init; }

    /// <summary>Fill of the thumb while it is dragged. Unset means the built-in pressed colour.</summary>
    public Union<SKColor, ThemeColor>? ThumbPressedColor { get; init; }

    /// <summary>Fill of the thumb while the bar cannot be used. Unset means the built-in disabled colour.</summary>
    public Union<SKColor, ThemeColor>? ThumbDisabledColor { get; init; }

    /// <summary>
    /// Colour of the one-pixel rules between each button and the track. Unset means the built-in
    /// separator colour. The rules do not change with interaction, matching the built-in bar.
    /// </summary>
    public Union<SKColor, ThemeColor>? SeparatorColor { get; init; }

    /// <summary>
    /// Chooses the colour for one part of the bar in one interaction state: the caller's override
    /// when the theme has one, and the built-in colour for that part and state otherwise.
    /// </summary>
    internal SKColor Resolve(ScrollbarPart part, ScrollbarState state)
    {
        if (OverrideFor(part, state) is { } chosen)
        {
            return Resolve(chosen);
        }

        return BuiltIn(part, state);
    }

    private Union<SKColor, ThemeColor>? OverrideFor(ScrollbarPart part, ScrollbarState state) => part switch
    {
        ScrollbarPart.Track => state switch
        {
            ScrollbarState.Hover => TrackHoverColor,
            ScrollbarState.Pressed => TrackPressedColor,
            ScrollbarState.Disabled => TrackDisabledColor,
            _ => TrackColor,
        },
        ScrollbarPart.Button => state switch
        {
            ScrollbarState.Hover => ButtonHoverColor,
            ScrollbarState.Pressed => ButtonPressedColor,
            ScrollbarState.Disabled => ButtonDisabledColor,
            _ => ButtonColor,
        },
        ScrollbarPart.Arrow => state switch
        {
            ScrollbarState.Hover => ArrowHoverColor,
            ScrollbarState.Pressed => ArrowPressedColor,
            ScrollbarState.Disabled => ArrowDisabledColor,
            _ => ArrowColor,
        },
        ScrollbarPart.Thumb => state switch
        {
            ScrollbarState.Hover => ThumbHoverColor,
            ScrollbarState.Pressed => ThumbPressedColor,
            ScrollbarState.Disabled => ThumbDisabledColor,
            _ => ThumbColor,
        },
        _ => SeparatorColor,
    };

    private static SKColor BuiltIn(ScrollbarPart part, ScrollbarState state) => part switch
    {
        ScrollbarPart.Track => state == ScrollbarState.Disabled
            ? Theme.DisabledBackground
            : Theme.Secondary,
        ScrollbarPart.Button => state switch
        {
            ScrollbarState.Hover => Theme.SecondaryHover,
            ScrollbarState.Pressed => Theme.SecondaryPressed,
            ScrollbarState.Disabled => Theme.DisabledBackground,
            _ => Theme.Secondary,
        },
        ScrollbarPart.Arrow => state == ScrollbarState.Disabled
            ? Theme.DisabledForeground
            : Theme.MutedForeground,
        ScrollbarPart.Thumb => state switch
        {
            ScrollbarState.Disabled => Theme.DisabledForeground.WithAlpha(0x30),
            ScrollbarState.Pressed => Theme.Accent,
            ScrollbarState.Hover => Theme.MutedForeground.WithAlpha(0x99),
            _ => Theme.MutedForeground.WithAlpha(0x66),
        },
        _ => Theme.Border,
    };

    private static SKColor Resolve(Union<SKColor, ThemeColor> color) =>
        color.Match(
            0,
            static (_, literal) => literal,
            static (_, role) => Theme.ColorOf(role));
}

/// <summary>The parts of a <see cref="ScrollBar"/> that a <see cref="ScrollbarTheme"/> colours.</summary>
internal enum ScrollbarPart
{
    /// <summary>The groove the thumb travels in, which is also the bar's surface.</summary>
    Track,

    /// <summary>One of the two arrow buttons.</summary>
    Button,

    /// <summary>The arrow glyph drawn in a button.</summary>
    Arrow,

    /// <summary>The draggable thumb.</summary>
    Thumb,

    /// <summary>The rules between the buttons and the track.</summary>
    Separator,
}

/// <summary>The interaction state a scrollbar part is painted in.</summary>
internal enum ScrollbarState
{
    /// <summary>The bar can be used and the part is neither hovered nor pressed.</summary>
    Enabled,

    /// <summary>The pointer is over the part.</summary>
    Hover,

    /// <summary>The part is being held down, or the thumb is being dragged.</summary>
    Pressed,

    /// <summary>The bar, or a container above it, is disabled.</summary>
    Disabled,
}
