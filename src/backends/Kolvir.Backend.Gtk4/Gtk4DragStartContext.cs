namespace Kolvir.Backend.Gtk4;

/// <summary>The native context captured for an explicit outbound drag at the GTK input boundary.</summary>
internal sealed record Gtk4DragStartContext(
    Gdk.Surface Surface,
    Gdk.Device Device,
    double X,
    double Y,
    uint Button,
    uint Time);
