using System.Text.Json;
using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>
/// Writes the window layer's snapshots as JSON.
/// </summary>
/// <remarks>
/// Written by hand, one property at a time, for the reason the whole feature is: a reviewer can read
/// a command and see the exact names on the wire, and nothing here goes through the reflection
/// serializer, so the layer stays trim- and AOT-safe. Nothing in this file reads the application -
/// it is handed values - which is what keeps the UI thread out of a socket write.
/// </remarks>
internal static class WindowJson
{
    /// <summary>
    /// Writes one window as the short form every listing uses.
    /// </summary>
    /// <remarks>
    /// <c>minimumClientSize</c> and <c>maximumClientSize</c> are the drag limits, in logical pixels.
    /// A backend with no limit reports <see cref="float.PositiveInfinity"/>, which is written as
    /// <c>null</c>: JSON has no infinity, and "no limit" is the fact a script is asking about. A
    /// number there means the limit is real.
    /// </remarks>
    public static void WriteSummary(Utf8JsonWriter writer, WindowSnapshot window)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(window);

        writer.WriteStartObject();
        WriteSummaryFields(writer, window);
        writer.WriteEndObject();
    }

    /// <summary>Writes one window in the detail form <c>window.get</c> answers with.</summary>
    public static void WriteDetail(Utf8JsonWriter writer, WindowDetailSnapshot detail)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(detail);

        writer.WriteStartObject();

        // The summary's fields at the top level rather than nested: a client that reads
        // `window.list` and then `window.get` should not have to look in two places for the title.
        WriteSummaryFields(writer, detail.Window);
        writer.WriteString("chrome", detail.Chrome);
        writer.WriteString("captionButtons", detail.CaptionButtons);

        writer.WriteStartObject("chromeCapabilities");
        writer.WriteBoolean("borderless", detail.CanGoBorderless);
        writer.WriteBoolean("captionButtons", detail.CanDrawCaptionButtons);
        writer.WriteBoolean("windowColors", detail.CanColorWindow);
        writer.WriteEndObject();

        WriteSize(writer, "hostClientSize", detail.HostClientSize);
        WriteControl(writer, "focused", detail.Focused);
        WriteControl(writer, "hovered", detail.Hovered);
        writer.WriteNumber("overlayCount", detail.OverlayCount);
        detail.Desync.Write(writer, "desync");

        if (detail.MenuBar is { } menu)
        {
            WriteMenuState(writer, "menu", menu);
        }
        else
        {
            writer.WriteNull("menu");
        }

        writer.WriteEndObject();
    }

    /// <summary>Writes the bar an addressable window shows, as a tree of menus and items.</summary>
    public static void WriteMenuBar(Utf8JsonWriter writer, string name, MenuBarSnapshot? bar)
    {
        ArgumentNullException.ThrowIfNull(writer);

        if (bar is null)
        {
            writer.WriteNull(name);
            return;
        }

        writer.WriteStartObject(name);
        writer.WriteString("presentation", bar.Presentation);
        writer.WriteString("owner", bar.Owner);
        writer.WriteStartArray("menus");

        foreach (MenuSnapshot menu in bar.Menus)
        {
            writer.WriteStartObject();
            writer.WriteString("path", menu.Path);
            writer.WriteString("text", menu.Text);
            writer.WriteString("displayText", menu.DisplayText);

            if (menu.Mnemonic is { } mnemonic)
            {
                writer.WriteString("mnemonic", mnemonic);
            }
            else
            {
                writer.WriteNull("mnemonic");
            }

            WriteMenuItems(writer, menu.Items);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    /// <summary>Writes the controls painted above a window's tree.</summary>
    public static void WriteOverlays(Utf8JsonWriter writer, string name, IReadOnlyList<OverlaySnapshot> overlays)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(overlays);

        writer.WriteStartArray(name);

        foreach (OverlaySnapshot overlay in overlays)
        {
            writer.WriteStartObject();
            writer.WriteNumber("index", overlay.Index);
            writer.WriteString("name", overlay.Name);

            if (overlay.Id is { } id)
            {
                writer.WriteString("id", id);
            }
            else
            {
                writer.WriteNull("id");
            }

            writer.WriteString("type", overlay.Type);
            WriteRect(writer, "bounds", overlay.Bounds);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    /// <summary>Writes the windows a window shows on top of itself, nested as they are owned.</summary>
    public static void WriteOwnedWindows(Utf8JsonWriter writer, string name, IReadOnlyList<OwnedWindowSnapshot> windows)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(windows);

        writer.WriteStartArray(name);

        foreach (OwnedWindowSnapshot window in windows)
        {
            writer.WriteStartObject();
            writer.WriteString("id", window.Id);
            writer.WriteString("title", window.Title);
            writer.WriteBoolean("shown", window.Shown);
            writer.WriteNumber("overlayCount", window.OverlayCount);
            WriteOwnedWindows(writer, "children", window.Children);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    /// <summary>Writes the live state of a window's menu bar, as <c>window.get</c> reports it.</summary>
    public static void WriteMenuState(Utf8JsonWriter writer, string name, MenuBarState state)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(state);

        writer.WriteStartObject(name);
        writer.WriteString("presentation", state.Presentation);
        writer.WriteString("owner", state.Owner);

        if (state.Open is { } open)
        {
            writer.WriteBoolean("open", open);

            if (state.OpenIndex is { } index)
            {
                writer.WriteNumber("openIndex", index);
            }
            else
            {
                writer.WriteNull("openIndex");
            }
        }
        else
        {
            // A bar the platform draws: the application cannot ask which menu is down, so it says
            // so rather than reporting "closed".
            writer.WriteNull("open");
            writer.WriteNull("openIndex");
        }

        writer.WriteEndObject();
    }

    /// <summary>Writes a size, with a non-finite component reported as null.</summary>
    public static void WriteSize(Utf8JsonWriter writer, string name, SKSize size)
    {
        ArgumentNullException.ThrowIfNull(writer);

        if (!float.IsFinite(size.Width) || !float.IsFinite(size.Height))
        {
            writer.WriteNull(name);
            return;
        }

        writer.WriteStartObject(name);
        writer.WriteNumber("width", size.Width);
        writer.WriteNumber("height", size.Height);
        writer.WriteEndObject();
    }

    /// <summary>Writes a point, with a non-finite component reported as null.</summary>
    public static void WritePoint(Utf8JsonWriter writer, string name, SKPoint point)
    {
        ArgumentNullException.ThrowIfNull(writer);

        if (!float.IsFinite(point.X) || !float.IsFinite(point.Y))
        {
            writer.WriteNull(name);
            return;
        }

        writer.WriteStartObject(name);
        writer.WriteNumber("x", point.X);
        writer.WriteNumber("y", point.Y);
        writer.WriteEndObject();
    }

    /// <summary>Writes a rectangle, with a non-finite component reported as null.</summary>
    public static void WriteRect(Utf8JsonWriter writer, string name, SKRect rect)
    {
        ArgumentNullException.ThrowIfNull(writer);

        if (!float.IsFinite(rect.Width) || !float.IsFinite(rect.Height)
            || !float.IsFinite(rect.Left) || !float.IsFinite(rect.Top))
        {
            writer.WriteNull(name);
            return;
        }

        writer.WriteStartObject(name);
        writer.WriteNumber("x", rect.Left);
        writer.WriteNumber("y", rect.Top);
        writer.WriteNumber("width", rect.Width);
        writer.WriteNumber("height", rect.Height);
        writer.WriteEndObject();
    }

    /// <summary>The short form's fields, without the object around them.</summary>
    private static void WriteSummaryFields(Utf8JsonWriter writer, WindowSnapshot window)
    {
        writer.WriteString("id", window.Id);
        writer.WriteString("title", window.Title);
        writer.WriteString("state", window.State);
        writer.WriteBoolean("shown", window.Shown);
        WriteSize(writer, "clientSize", window.ClientSize);
        WritePoint(writer, "location", window.Location);
        WriteSize(writer, "minimumClientSize", window.MinimumClientSize);
        WriteSize(writer, "maximumClientSize", window.MaximumClientSize);
        writer.WriteBoolean("resizable", window.Resizable);
        writer.WriteBoolean("topMost", window.TopMost);
        writer.WriteBoolean("hasMenuBar", window.HasMenuBar);
        writer.WriteBoolean("ownsWindows", window.OwnsWindows);

        if (window.OwnerId is { } ownerId)
        {
            writer.WriteString("ownerId", ownerId);
        }
        else
        {
            writer.WriteNull("ownerId");
        }

        writer.WriteNumber("scaleFactor", window.ScaleFactor);

        // The same derivation `app` uses for a screen, so one factor means the same thing in both
        // places rather than two spellings of DPI.
        writer.WriteNumber("dpi", Math.Round(96.0 * window.ScaleFactor, 3));
    }

    private static void WriteControl(Utf8JsonWriter writer, string name, ControlReference? control)
    {
        if (control is null)
        {
            writer.WriteNull(name);
            return;
        }

        writer.WriteStartObject(name);
        writer.WriteString("name", control.Name);

        if (control.Id is { } id)
        {
            writer.WriteString("id", id);
        }
        else
        {
            writer.WriteNull("id");
        }

        writer.WriteString("type", control.Type);
        writer.WriteEndObject();
    }

    private static void WriteMenuItems(Utf8JsonWriter writer, IReadOnlyList<MenuItemSnapshot> items)
    {
        writer.WriteStartArray("items");

        foreach (MenuItemSnapshot item in items)
        {
            writer.WriteStartObject();
            writer.WriteString("path", item.Path);
            writer.WriteString("text", item.Text);
            writer.WriteString("displayText", item.DisplayText);
            writer.WriteBoolean("enabled", item.Enabled);
            writer.WriteBoolean("checked", item.Checked);
            writer.WriteBoolean("default", item.IsDefault);
            writer.WriteBoolean("separator", item.IsSeparator);
            writer.WriteBoolean("submenu", item.HasSubMenu);
            writer.WriteBoolean("control", item.HasControl);

            if (item.Shortcut is { } shortcut)
            {
                writer.WriteString("shortcut", shortcut);
            }
            else
            {
                writer.WriteNull("shortcut");
            }

            WriteMenuItems(writer, item.Items);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }
}
