using AppKit;
using Foundation;
using ObjCRuntime;
using SkiaSharp;

namespace Kolvir.Backend.AppKit;

/// <summary>
/// What a drag over the view would do, in the backend's own terms. The bits are the backend's, so
/// the assembly can describe a drag without naming any type from the drag and drop feature.
/// </summary>
[Flags]
public enum AppKitDragEffect
{
    /// <summary>Nothing: the view refuses the drag and AppKit shows a "no drop" cursor.</summary>
    None = 0,

    /// <summary>The view takes a copy; the source keeps its original.</summary>
    Copy = 1,

    /// <summary>The view takes the data away, so the source may delete its original.</summary>
    Move = 2,

    /// <summary>The view keeps a reference to the data instead of a copy of it.</summary>
    Link = 4,
}

/// <summary>
/// A lazy reader over the pasteboard of a drag over the view: the types it offered, the actions the
/// source allows, and the modifier keys that were down.
/// </summary>
/// <remarks>
/// AppKit hands the pasteboard over at drag enter and keeps it valid for the drag, so the payload
/// holds the pasteboard and reads a type only when the feature asks for it. That keeps a drag that
/// carries a large image or a promised file from reading anything until a handler needs it.
/// </remarks>
public sealed class AppKitDragPayload
{
    private readonly NSPasteboard _pasteboard;

    /// <summary>Creates a payload over a dragged pasteboard.</summary>
    /// <param name="pasteboard">The pasteboard AppKit reports for the drag.</param>
    /// <param name="types">The pasteboard types the drag offers.</param>
    /// <param name="allowedEffects">What the drag source allows the view to do.</param>
    /// <param name="modifiers">The modifier keys held down.</param>
    public AppKitDragPayload(
        NSPasteboard pasteboard,
        IReadOnlyList<string> types,
        AppKitDragEffect allowedEffects,
        Modifiers modifiers)
    {
        ArgumentNullException.ThrowIfNull(pasteboard);
        ArgumentNullException.ThrowIfNull(types);
        _pasteboard = pasteboard;
        Types = types;
        AllowedEffects = allowedEffects;
        Modifiers = modifiers;
    }

    /// <summary>The pasteboard types the drag offers.</summary>
    public IReadOnlyList<string> Types { get; }

    /// <summary>What the drag source allows the view to do.</summary>
    public AppKitDragEffect AllowedEffects { get; }

    /// <summary>The modifier keys held down.</summary>
    public Modifiers Modifiers { get; }

    /// <summary>Reads one pasteboard type as bytes, or null when it is absent.</summary>
    /// <param name="type">The pasteboard type.</param>
    public byte[]? ReadBytes(string type)
    {
        try
        {
            var data = _pasteboard.GetDataForType(type);
            return data is null || data.Length.ToUInt64() == 0 ? null : data.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Reads one pasteboard type as a string, or null when it is absent.</summary>
    /// <param name="type">The pasteboard type.</param>
    public string? ReadString(string type)
    {
        try
        {
            return _pasteboard.GetStringForType(type);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The absolute URLs the pasteboard carries, file and web alike.</summary>
    public IReadOnlyList<string> ReadUrls()
    {
        var urls = new List<string>();
        try
        {
            var objects = _pasteboard.ReadObjectsForClasses([new Class(typeof(NSUrl))], null!);
            if (objects is not null)
            {
                foreach (var value in objects)
                {
                    if (value is NSUrl { AbsoluteString: { Length: > 0 } absolute })
                    {
                        urls.Add(absolute);
                    }
                }
            }
        }
        catch (Exception)
        {
            // The pasteboard may have gone away with the drag.
        }

        return urls;
    }

    /// <summary>The full paths of the local files the drag carries.</summary>
    public IReadOnlyList<string> ReadFilePaths()
    {
        var paths = new List<string>();
        try
        {
            var objects = _pasteboard.ReadObjectsForClasses([new Class(typeof(NSUrl))], null!);
            if (objects is not null)
            {
                foreach (var value in objects)
                {
                    if (value is NSUrl { IsFileUrl: true, Path: { Length: > 0 } path })
                    {
                        paths.Add(path);
                    }
                }
            }

            if (paths.Count == 0 && _pasteboard.GetPropertyListForType("NSFilenamesPboardType") is NSArray legacy)
            {
                foreach (var value in legacy)
                {
                    if (value is NSString text)
                    {
                        var path = (string)text;
                        if (!string.IsNullOrEmpty(path))
                        {
                            paths.Add(path);
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
            // The pasteboard may have gone away with the drag.
        }

        return paths;
    }
}

/// <summary>
/// Receives the drags a view is registered for, and says what the view would do with them.
/// </summary>
/// <remarks>
/// The overrides AppKit sends a drag to have to live on the view itself, so the view cannot shed
/// them; what it can shed is everything they mean. A view with no sink never registers for a
/// dragged type, which is what keeps an application that does not use the feature free of it.
/// <para>
/// The sink is public because its implementation lives in a feature package, and a backend must
/// not reference a feature package. A public type in the backend is the only thing the two can
/// share, so this is the seam: the view speaks it, the feature implements it, and neither names the
/// other. Nothing here is named after a feature, so an application that never opted in carries the
/// interface and never an implementation of it.
/// </para>
/// </remarks>
public interface IAppKitDragSink
{
    /// <summary>The pasteboard types the view should register for, from the feature's formats.</summary>
    IReadOnlyList<string> DraggedTypes { get; }

    /// <summary>Reports a drag entering the view, and what a drop there would do.</summary>
    /// <param name="location">The pointer, in the view's own coordinates.</param>
    /// <param name="payload">What the drag carries.</param>
    AppKitDragEffect DragEntered(SKPoint location, AppKitDragPayload payload);

    /// <summary>Reports a drag moving over the view, and what a drop there would do.</summary>
    /// <param name="location">The pointer, in the view's own coordinates.</param>
    /// <param name="payload">What the drag carries.</param>
    AppKitDragEffect DragUpdated(SKPoint location, AppKitDragPayload payload);

    /// <summary>Reports a drag leaving the view without being dropped.</summary>
    void DragExited();

    /// <summary>Reports a drag released over the view, and what the view did with it.</summary>
    /// <param name="location">The pointer, in the view's own coordinates.</param>
    /// <param name="payload">What the drag carries.</param>
    AppKitDragEffect Dropped(SKPoint location, AppKitDragPayload payload);
}
