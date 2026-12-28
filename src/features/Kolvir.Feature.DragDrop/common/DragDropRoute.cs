using SkiaSharp;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// A supported low-level way to feed drag phases into a window's control tree.
/// </summary>
/// <remarks>
/// The built-in native adapters use this internally; it is public only so a third-party platform
/// adapter can route drags without reflecting into the feature's internals. Ordinary applications
/// use <c>AllowDrop</c> and the drag handler methods instead.
/// </remarks>
public sealed class DragDropRoute
{
    private readonly DragDropRouter _router;

    private DragDropRoute(DragDropRouter router) => _router = router;

    /// <summary>The route installed for <paramref name="window"/>.</summary>
    /// <param name="window">The window whose control tree the route targets.</param>
    public static DragDropRoute For(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return new DragDropRoute(DragDropRouter.For(window));
    }

    /// <summary>Routes the start of a drag and returns the effect the target accepted.</summary>
    /// <param name="location">The pointer in host coordinates.</param>
    /// <param name="data">The payload being dragged.</param>
    /// <param name="allowedEffects">What the drag source allows the target to do.</param>
    /// <param name="modifiers">The modifier keys held down.</param>
    public DragDropEffects DragEnter(
        SKPoint location,
        DataObject data,
        DragDropEffects allowedEffects,
        Modifiers modifiers = Modifiers.None) =>
        _router.DragEnter(location, data, allowedEffects, modifiers);

    /// <summary>Routes a drag move and returns the effect the target accepts.</summary>
    /// <param name="location">The pointer in host coordinates.</param>
    /// <param name="data">The payload being dragged.</param>
    /// <param name="allowedEffects">What the drag source allows the target to do.</param>
    /// <param name="modifiers">The modifier keys held down.</param>
    public DragDropEffects DragOver(
        SKPoint location,
        DataObject data,
        DragDropEffects allowedEffects,
        Modifiers modifiers = Modifiers.None) =>
        _router.DragOver(location, data, allowedEffects, modifiers);

    /// <summary>Routes the end of a drag and returns the effect the target performed.</summary>
    /// <param name="location">The pointer in host coordinates.</param>
    /// <param name="data">The payload being dropped.</param>
    /// <param name="allowedEffects">What the drag source allows the target to do.</param>
    /// <param name="modifiers">The modifier keys held down.</param>
    public DragDropEffects DragDrop(
        SKPoint location,
        DataObject data,
        DragDropEffects allowedEffects,
        Modifiers modifiers = Modifiers.None) =>
        _router.DragDrop(location, data, allowedEffects, modifiers);

    /// <summary>Tells the control under the pointer that the drag left, or was cancelled.</summary>
    public void DragLeave() => _router.DragLeave();
}
