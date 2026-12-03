using Kolvir.Spans;
using Kolvir.Undo;
using XDock = Kolvir.DockStyle;

namespace Kolvir.Demo;

/// <summary>
/// The rich text page: a label whose spans carry their own look.
/// </summary>
internal sealed class RichTextPage : DemoPage
{
    /// <summary>Builds the page, once, for the life of the window.</summary>
    /// <param name="shell">The window the page is shown in.</param>
    public RichTextPage(DemoUi shell) : base(shell) => Initialize(Build());

    private Panel Build()
    {
        var card = Card();

        card.Controls.Add(new Label("Rich label")
        {
            Dock = XDock.Top,
            AutoSize = false,
            Height = 26f,
            Font = Theme.EmphasizedFont,
            TextAlign = ContentAlignment.BottomLeft,
            Margin = new Thickness(0f, 0f, 0f, 6f),
        });

        var rich = new RichLabel
        {
            Dock = XDock.Top,
            AutoSize = true,
            WrapText = true,
            Font = Theme.DefaultFont,
            Selectable = true,
        };

        rich.AddText("One flow of ");
        rich.AddSpan(new TextSpan("bold") { Bold = true });
        rich.AddText(", ");
        rich.AddSpan(new TextSpan("italic") { Italic = true });
        rich.AddText(", ");
        rich.AddSpan(new TextSpan("underline test") { Underline = true });
        rich.AddText(", ");
        rich.AddSpan(new TextSpan("colour") { ForeColor = ThemeColor.Accent });
        rich.AddText(" and ");
        rich.AddSpan(new TextSpan("struck") { Strikethrough = true });
        rich.AddText(" text, plus a ");

        var link = rich.AddLink("clickable link", span => SetStatus($"Link span clicked: \"{span.Text}\" (tag: {span.Tag ?? "none"})."));
        link.Tag = "demo";
        link.AddMouseEnterHandler(_ => SetStatus("Pointer entered a link span - spans receive mouse events."));
        link.AddMouseLeaveHandler(_ => SetStatus("Pointer left the link span."));

        rich.AddText(". Only the glyphs of a span are hit-tested.");
        rich.AddText("\nLive chips in the flow, aligned per line: ");
        rich.AddInlineControl(Chip("top"), InlineAlignment.Top);
        rich.AddText(" ");
        rich.AddInlineControl(Chip("middle"), InlineAlignment.Center);
        rich.AddText(" ");
        rich.AddInlineControl(Chip("bottom"), InlineAlignment.Bottom);

        // Sub- and superscript: one run moves off the line's natural baseline while the rest of the
        // line stays on it. The line box grows to contain the run, so a raised one is not clipped.
        rich.AddText("\nH");
        rich.AddSpan(new TextSpan("2") { VerticalShift = VerticalShift.Ex(-0.45f) });
        rich.AddText("O and E = mc");
        rich.AddSpan(new TextSpan("2") { VerticalShift = VerticalShift.Ex(0.75f) });
        rich.AddText(", with the digits kept at the text size.");

        // Each font-relative unit, one of its own, so the three distances are visibly different and
        // the label after each run says which unit it is.
        rich.AddText("\nEach unit, raised by one of itself: ");
        rich.AddSpan(new TextSpan("ex") { VerticalShift = VerticalShift.Ex(1f) });
        rich.AddText(" = 1ex, ");
        rich.AddSpan(new TextSpan("cap") { VerticalShift = VerticalShift.CapHeight(1f) });
        rich.AddText(" = 1 cap height, ");
        rich.AddSpan(new TextSpan("em") { VerticalShift = VerticalShift.Em(1f) });
        rich.AddText(" = 1em, and ");
        rich.AddSpan(new TextSpan("down") { VerticalShift = VerticalShift.Ex(-0.75f) });
        rich.AddText(" = below the baseline.");

        // The composition the guide recommends: a conventional superscript is a shift and a smaller
        // size written together, which reads differently from the same shift on a full-size run.
        float scriptSize = Theme.DefaultFont.Size * 0.7f;
        rich.AddText("\nClassic superscript: x");
        rich.AddSpan(new TextSpan("2") { FontSize = scriptSize, VerticalShift = VerticalShift.Ex(0.6f) });
        rich.AddText(" shifted and smaller, beside x");
        rich.AddSpan(new TextSpan("2") { VerticalShift = VerticalShift.Ex(0.6f) });
        rich.AddText(" shifted alone.");

        // The two copy flavours are offered only while part of the label is selected, so a
        // right-click with nothing to copy still reaches the host's page menu - the rule the host's
        // own handler states. A control-level menu is what shadows that handler, so it is assigned
        // and cleared with the selection rather than installed for the life of the page.
        var copyMenu = BuildRichTextMenu(rich);
        OnHostAvailable(rich, host =>
        {
            void SyncMenu() => rich.ContextMenu = host.Selection.Contains(rich) ? copyMenu : null;

            host.Selection.AddChangedHandler(_ => SyncMenu());
            SyncMenu();
        });

        card.Controls.Add(rich);
        return card;
    }

    /// <summary>
    /// The menu the rich label offers while something is selected: the two copy flavours, both of
    /// which put the selection on the clipboard, plus the formatting and undo items the page shows.
    /// </summary>
    /// <param name="rich">The label whose selection the copy items act on.</param>
    /// <returns>The menu.</returns>
    private ContextMenu BuildRichTextMenu(RichLabel rich)
    {
        var formatting = new MenuItem("Show formatting", () =>
            SetStatus("'Show formatting' picked - a checked item shows a tick."))
        {
            Checked = true,
            Shortcut = new Shortcut(Key.F, Modifiers.Control | Modifiers.Shift),
        };

        var menu = new ContextMenu();

        // Both rows carry the shortcut the host dispatches for them, taken from the host rather than
        // written out here, so the hint beside a row cannot promise a key that does something else.
        menu.Add(new MenuItem("Copy rich text", () => Copy(rich, withFormatting: true))
        {
            IsDefault = true,
            Shortcut = UiHost.CopySelectionShortcut,
        });

        menu.Add(new MenuItem("Copy as plain text", () => Copy(rich, withFormatting: false))
        {
            Shortcut = UiHost.CopySelectionAsPlainTextShortcut,
        });

        menu.AddSeparator();
        menu.Add(formatting);
        menu.Add(new MenuItem("Undo formatting", null) { Enabled = false, Shortcut = new Shortcut(Key.Z) });
        return menu;
    }

    /// <summary>
    /// Copies the current selection through the host, either with its markup or as plain text, and
    /// says in the status line what happened. The work is the host's: the same call its Ctrl+C and
    /// Ctrl+Shift+C make, so a row and its shortcut cannot do different things.
    /// </summary>
    /// <param name="label">The label the selection belongs to.</param>
    /// <param name="withFormatting">Whether to carry the markup as well as the text.</param>
    private void Copy(RichLabel label, bool withFormatting)
    {
        if (label.Host is not { } host)
        {
            return;
        }

        int characters = host.Selection.GetText(host.SelectionTextSeparator).Length;
        bool copied = withFormatting ? host.CopySelection() : host.CopySelectionAsPlainText();

        if (!copied)
        {
            SetStatus("Nothing is selected in the rich label, so there was nothing to copy.");
            return;
        }

        string what = withFormatting ? "with its formatting" : "as plain text";
        SetStatus($"Copied {characters} character(s) from the rich label {what}.");
    }
}
