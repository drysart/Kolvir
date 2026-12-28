namespace Kolvir.Feature.DragDrop;

/// <summary>
/// The drag and drop members a control gains by opting into the feature: whether it accepts drops,
/// and the four phases a drop target is told about.
/// </summary>
/// <remarks>
/// <para>
/// These are extension members rather than members of <see cref="Control"/>, because drag and
/// drop is a rung-3 feature: an application that never calls the backend's <c>AddDragDrop</c> gets
/// none of this code, and a control carries no state for it. The state is created the first time
/// something asks for it and lives in a table keyed by the control, so a control that never accepts
/// a drop costs nothing at all.
/// </para>
/// <para>
/// The receiver is an ordinary control, so nothing has to be created differently:
/// <code>
/// panel.AllowDrop = true;
/// panel.AddDragDropHandler((_, e) =&gt; Open(e.Data));
/// </code>
/// </para>
/// </remarks>
public static class DragDropControlExtensions
{
    extension(Control control)
    {
        /// <summary>
        /// True to let the user drop data on this control, which makes the control a candidate for
        /// the drag phases. When a control under the pointer does not accept drops, the nearest
        /// ancestor that does gets them instead, so a panel can accept drops for everything it
        /// contains.
        /// </summary>
        public bool AllowDrop
        {
            get => DragDropState.Find(control)?.AllowDrop == true;
            set => DragDropState.Get(control).AllowDrop = value;
        }

        /// <summary>
        /// Adds a handler that runs when a drag enters the control. It only runs when
        /// <c>AllowDrop</c> is set.
        /// </summary>
        /// <param name="handler">The handler to add.</param>
        public IDisposable AddDragEnterHandler(Action<object, DragEventArgs> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);

            var state = DragDropState.Get(control);
            state.AddDragEnter(handler);
            return new HandlerToken<Action<object, DragEventArgs>>(
                state.RemoveDragEnter,
                handler);
        }

        /// <summary>Removes a handler that <see cref="AddDragEnterHandler"/> added.</summary>
        /// <param name="handler">The handler to remove.</param>
        public void RemoveDragEnterHandler(Action<object, DragEventArgs> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);

            DragDropState.Find(control)?.RemoveDragEnter(handler);
        }

        /// <summary>
        /// Adds a handler that runs as a drag moves over the control. It only runs when
        /// <c>AllowDrop</c> is set.
        /// </summary>
        /// <param name="handler">The handler to add.</param>
        public IDisposable AddDragOverHandler(Action<object, DragEventArgs> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);

            var state = DragDropState.Get(control);
            state.AddDragOver(handler);
            return new HandlerToken<Action<object, DragEventArgs>>(
                state.RemoveDragOver,
                handler);
        }

        /// <summary>Removes a handler that <see cref="AddDragOverHandler"/> added.</summary>
        /// <param name="handler">The handler to remove.</param>
        public void RemoveDragOverHandler(Action<object, DragEventArgs> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);

            DragDropState.Find(control)?.RemoveDragOver(handler);
        }

        /// <summary>
        /// Adds a handler that runs when a drag leaves the control or the drag is cancelled.
        /// </summary>
        /// <param name="handler">The handler to add.</param>
        public IDisposable AddDragLeaveHandler(Action<object> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);

            var state = DragDropState.Get(control);
            state.AddDragLeave(handler);
            return new HandlerToken<Action<object>>(state.RemoveDragLeave, handler);
        }

        /// <summary>Removes a handler that <see cref="AddDragLeaveHandler"/> added.</summary>
        /// <param name="handler">The handler to remove.</param>
        public void RemoveDragLeaveHandler(Action<object> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);

            DragDropState.Find(control)?.RemoveDragLeave(handler);
        }

        /// <summary>
        /// Adds a handler that runs when the user releases a drag over the control. It only runs
        /// when <c>AllowDrop</c> is set.
        /// </summary>
        /// <param name="handler">The handler to add.</param>
        public IDisposable AddDragDropHandler(Action<object, DragEventArgs> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);

            var state = DragDropState.Get(control);
            state.AddDragDrop(handler);
            return new HandlerToken<Action<object, DragEventArgs>>(
                state.RemoveDragDrop,
                handler);
        }

        /// <summary>Removes a handler that <see cref="AddDragDropHandler"/> added.</summary>
        /// <param name="handler">The handler to remove.</param>
        public void RemoveDragDropHandler(Action<object, DragEventArgs> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);

            DragDropState.Find(control)?.RemoveDragDrop(handler);
        }

        /// <summary>
        /// Starts an outbound native drag explicitly and returns a task that completes with the
        /// effect the receiver performed.
        /// </summary>
        /// <param name="data">The payload to drag. It stays owned by the caller for the drag.</param>
        /// <param name="allowedEffects">The effects the receiver may perform.</param>
        /// <param name="options">Optional drag image and callbacks.</param>
        /// <returns>
        /// A pending task while the drag is active; it completes with the final effect, or faults
        /// when the request could not be scheduled.
        /// </returns>
        /// <remarks>
        /// Call this on the UI thread while a pointer gesture is active, typically from a mouse-move
        /// or mouse-drag handler. The native drag starts only after the initiating application code
        /// returns to the platform's dispatch boundary; this method itself never blocks in a nested
        /// loop. Awaiting the result from an event handler is fine, provided the call itself is made
        /// before the handler yields.
        /// </remarks>
        public Task<DragDropEffects> DoDragDropAsync(
            DataObject data,
            DragDropEffects allowedEffects,
            DragDropSourceOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(control);
            ArgumentNullException.ThrowIfNull(data);

            return DragDropSourceManager.DoDragDrop(control, data, allowedEffects, options);
        }
    }
}
