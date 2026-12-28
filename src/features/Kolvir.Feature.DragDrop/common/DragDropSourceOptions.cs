using SkiaSharp;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// Optional settings and callbacks for an outbound drag started with <see cref="DragDropControlExtensions.DoDragDropAsync"/>.
/// </summary>
public sealed class DragDropSourceOptions
{
    /// <summary>The image the platform shows under the pointer while dragging, when supported.</summary>
    public SKBitmap? DragImage { get; set; }

    /// <summary>The point inside <see cref="DragImage"/> that should sit under the pointer.</summary>
    public SKPoint DragImageHotspot { get; set; }

    /// <summary>
    /// Called when the platform asks whether the drag should continue, drop, or cancel. Fully
    /// controllable on Windows; best-effort on macOS and GTK4.
    /// </summary>
    public Func<DragDropQueryContinueEventArgs, DragDropAction>? QueryContinueDrag { get; set; }

    /// <summary>Called when the effect proposed by the target changes, or when the pointer moves.</summary>
    public Action<DragDropFeedbackEventArgs>? GiveFeedback { get; set; }

    /// <summary>Called once on the UI thread when the drag ends, is canceled, or fails.</summary>
    public Action<DragDropEndedEventArgs>? DragEnded { get; set; }
}

/// <summary>An immutable copy of the source options captured when the drag request is created.</summary>
internal sealed class DragDropSourceOptionsSnapshot
{
    private DragDropSourceOptionsSnapshot(
        SKBitmap? dragImage,
        SKPoint dragImageHotspot,
        Func<DragDropQueryContinueEventArgs, DragDropAction>? queryContinueDrag,
        Action<DragDropFeedbackEventArgs>? giveFeedback,
        Action<DragDropEndedEventArgs>? dragEnded)
    {
        DragImage = dragImage;
        DragImageHotspot = dragImageHotspot;
        QueryContinueDrag = queryContinueDrag;
        GiveFeedback = giveFeedback;
        DragEnded = dragEnded;
    }

    public SKBitmap? DragImage { get; }

    public SKPoint DragImageHotspot { get; }

    public Func<DragDropQueryContinueEventArgs, DragDropAction>? QueryContinueDrag { get; }

    public Action<DragDropFeedbackEventArgs>? GiveFeedback { get; }

    public Action<DragDropEndedEventArgs>? DragEnded { get; }

    public static DragDropSourceOptionsSnapshot Capture(DragDropSourceOptions? options) =>
        options is null
            ? new DragDropSourceOptionsSnapshot(null, default, null, null, null)
            : new DragDropSourceOptionsSnapshot(
                options.DragImage,
                options.DragImageHotspot,
                options.QueryContinueDrag,
                options.GiveFeedback,
                options.DragEnded);
}
