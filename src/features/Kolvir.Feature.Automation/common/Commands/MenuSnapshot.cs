using System.Globalization;

namespace Kolvir.Feature.Automation;

/// <summary>
/// One entry of a drop-down, copied out of the application's menu model.
/// </summary>
/// <remarks>
/// <para>
/// <b>The path is the item's address.</b> <see cref="Path"/> is the index of the top-level menu and
/// then the index of each item below it - <c>"0"</c>, <c>"0.2"</c>, <c>"0.2.1"</c> - which is exactly
/// the order a person reads the menu in, always exists, and survives nothing. It is the honest form of
/// identity for a menu item: <see cref="MenuItem"/> carries no id, its text may be localised, and an
/// index is what a menu presentation itself uses to find an item. A script records the path it used
/// and the text beside it, so a reordered menu is a mismatch it can see rather than a click that lands
/// on the wrong entry.
/// </para>
/// <para>
/// <see cref="Enabled"/>, <see cref="Checked"/> and <see cref="Shortcut"/> are live values read at the
/// moment of the request, not a description of how the menu was built: a menu item whose enabled state
/// follows the selection is reported in the state the user would have seen.
/// </para>
/// </remarks>
internal sealed record MenuItemSnapshot
{
    public required string Path { get; init; }

    public required string Text { get; init; }

    public required string DisplayText { get; init; }

    public required bool Enabled { get; init; }

    public required bool Checked { get; init; }

    public required bool IsDefault { get; init; }

    public required bool IsSeparator { get; init; }

    /// <summary>True when the item opens a submenu rather than running a command itself.</summary>
    public required bool HasSubMenu { get; init; }

    /// <summary>True for the row that hosts a control - a slider, a text box, a colour swatch.</summary>
    public required bool HasControl { get; init; }

    /// <summary>The accelerator hint a presentation draws, or null for none.</summary>
    public string? Shortcut { get; init; }

    /// <summary>The items of the submenu this item opens, or an empty list.</summary>
    public required List<MenuItemSnapshot> Items { get; init; }

    /// <summary>Reads one item. Plain data, so no thread affinity; the caller still marshals.</summary>
    public static MenuItemSnapshot Take(MenuItem item, string path)
    {
        ArgumentNullException.ThrowIfNull(item);

        var children = new List<MenuItemSnapshot>(item.SubItems.Count);

        for (int index = 0; index < item.SubItems.Count; index++)
        {
            children.Add(Take(item.SubItems[index], $"{path}.{Number(index)}"));
        }

        return new MenuItemSnapshot
        {
            Path = path,
            Text = item.Text,
            DisplayText = item.DisplayText,
            Enabled = item.Enabled,
            Checked = item.Checked,
            IsDefault = item.IsDefault,
            IsSeparator = item.IsSeparator,
            HasSubMenu = item.HasSubMenu,
            HasControl = item.Control is not null,
            Shortcut = item.ShortcutDisplayText,
            Items = children,
        };
    }

    internal static string Number(int index) => index.ToString(CultureInfo.InvariantCulture);
}

/// <summary>One top-level menu of a bar, and everything it drops down.</summary>
internal sealed record MenuSnapshot
{
    public required string Path { get; init; }

    public required string Text { get; init; }

    public required string DisplayText { get; init; }

    /// <summary>The mnemonic character the text marks, or null when it marks none.</summary>
    public string? Mnemonic { get; init; }

    public required List<MenuItemSnapshot> Items { get; init; }

    /// <summary>Reads one top-level menu. The caller marshals.</summary>
    public static MenuSnapshot Take(Menu menu, string path)
    {
        ArgumentNullException.ThrowIfNull(menu);

        var items = new List<MenuItemSnapshot>(menu.Items.Count);

        for (int index = 0; index < menu.Items.Count; index++)
        {
            items.Add(MenuItemSnapshot.Take(menu.Items[index], $"{path}.{MenuItemSnapshot.Number(index)}"));
        }

        return new MenuSnapshot
        {
            Path = path,
            Text = menu.Text,
            DisplayText = menu.DisplayText,
            Mnemonic = menu.Mnemonic == '\0' ? null : menu.Mnemonic.ToString(),
            Items = items,
        };
    }
}

/// <summary>
/// The complete menu bar of one window: the menus, their items, and which bar it actually is.
/// </summary>
/// <remarks>
/// <para>
/// <b>Which bar is authoritative.</b> It is the model - <see cref="Window.MenuBar"/>, falling back
/// to <see cref="ApplicationOptions.MenuBar"/> - for every presentation mode, because the
/// presentations are built from it rather than the other way round: <see cref="MenuBarView"/>
/// draws the same <see cref="MenuBar"/> object, and the macOS backend mirrors the active window's
/// bar into the system one. <see cref="Owner"/> says which of the two the window is showing and
/// <see cref="Presentation"/> says who draws it, so a script never has to guess.
/// </para>
/// <para>
/// A window whose bar is inherited reports <c>owner: "application"</c>: assigning a bar to a window
/// overrides the application's, and clearing it goes back to inheriting, so "which one is showing"
/// is a real question with two answers.
/// </para>
/// </remarks>
internal sealed record MenuBarSnapshot
{
    public required string Presentation { get; init; }

    public required string Owner { get; init; }

    public required List<MenuSnapshot> Menus { get; init; }

    /// <summary>Reads the bar a window shows, or null when it shows none. The caller marshals.</summary>
    public static MenuBarSnapshot? Take(Application application, Window window)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(window);

        MenuBar? bar = window.MenuBar ?? application.Options.MenuBar;

        if (bar is null)
        {
            return null;
        }

        var menus = new List<MenuSnapshot>(bar.Menus.Count);

        for (int index = 0; index < bar.Menus.Count; index++)
        {
            menus.Add(MenuSnapshot.Take(bar.Menus[index], MenuItemSnapshot.Number(index)));
        }

        return new MenuBarSnapshot
        {
            Presentation = WindowText.PresentationName(application.Options.MenuPresentation),
            Owner = window.MenuBar is not null ? "window" : "application",
            Menus = menus,
        };
    }
}
