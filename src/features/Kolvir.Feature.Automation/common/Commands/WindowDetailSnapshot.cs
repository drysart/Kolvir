using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>
/// Everything <c>window.get</c> reports: the summary every listing carries, plus what only makes
/// sense for one window.
/// </summary>
/// <remarks>
/// <para>
/// The split from <see cref="WindowSnapshot"/> is deliberate rather than cosmetic. A listing has to
/// stay cheap - it runs once per window and a script polls it - while a detail read touches the
/// backend half a dozen more times (chrome, caption buttons, the host's layout size, the focused and
/// hovered controls). Keeping them apart makes the cost of each command visible in its own type.
/// </para>
/// <para>
/// <b>There is no scroll state here.</b> A scroll position belongs to a control - a panel, a
/// list, a text box - and reading it from the window would mean asking one of them, which is layer
/// 3's surface. What the window can answer honestly is whether a menu is down, and that is
/// <see cref="MenuBar"/>.
/// </para>
/// </remarks>
internal sealed record WindowDetailSnapshot
{
    public required WindowSnapshot Window { get; init; }

    /// <summary><c>system</c> or <c>borderless</c>: how much of the window the platform draws.</summary>
    public required string Chrome { get; init; }

    /// <summary><c>platform</c> or <c>none</c>: whether the platform draws the caption buttons.</summary>
    public required string CaptionButtons { get; init; }

    /// <summary>What the backend says it can honour, read before an application reaches for chrome.</summary>
    public required bool CanGoBorderless { get; init; }

    public required bool CanDrawCaptionButtons { get; init; }

    public required bool CanColorWindow { get; init; }

    /// <summary>
    /// The host's own client size, in logical pixels. Normally the same number as the window's, and
    /// different when a resize has been deferred to the next loop turn - which is the one case where
    /// what layout used and what the window was asked for disagree.
    /// </summary>
    public required SKSize HostClientSize { get; init; }

    public ControlReference? Focused { get; init; }

    public ControlReference? Hovered { get; init; }

    /// <summary>How many controls are painted above the tree. <c>window.subwindows</c> lists them.</summary>
    public required int OverlayCount { get; init; }

    /// <summary>
    /// Which input modes this window's interactions have arrived in, and whether they mixed.
    /// </summary>
    /// <remarks>
    /// The observation side of D3's rule: a window whose hover state was set virtually and whose next
    /// observation comes from a native capture is in two worlds at once, and this is where a script is
    /// told so rather than left to work it out from a screenshot that looks wrong for no reason.
    /// </remarks>
    public required MixedState Desync { get; init; }

    /// <summary>The menu bar's live state, or null when the window shows no bar.</summary>
    public MenuBarState? MenuBar { get; init; }

    /// <summary>Takes the detail snapshot of <paramref name="window"/>. UI-thread only, and the caller marshals.</summary>
    public static WindowDetailSnapshot Take(
        CommandContext context,
        Window window,
        IReadOnlyList<Window> windows)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(windows);

        ChromeCapabilities capabilities = window.ChromeCapabilities;

        return new WindowDetailSnapshot
        {
            Window = WindowSnapshot.Take(context.Windows, window, windows),
            Chrome = WindowText.ChromeName(window.Chrome),
            CaptionButtons = WindowText.CaptionButtonsName(window.CaptionButtons),
            CanGoBorderless = capabilities.Borderless,
            CanDrawCaptionButtons = capabilities.CaptionButtons,
            CanColorWindow = capabilities.WindowColors,
            HostClientSize = window.Host.ClientSize,
            Focused = ControlReference.Take(window.Host.FocusedControl),
            Hovered = ControlReference.Take(window.Host.HoveredControl),
            OverlayCount = window.Host.Overlays.Count,
            Desync = context.Modes.Of(window),
            MenuBar = window.MenuBar is null && context.Application.Options.MenuBar is null
                ? null
                : MenuBarState.Take(context.Application, window),
        };
    }
}
