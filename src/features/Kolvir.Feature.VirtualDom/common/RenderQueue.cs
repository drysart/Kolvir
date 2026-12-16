namespace Kolvir.Feature.VirtualDom;

/// <summary>
/// The components that have asked to be rendered, drained once per frame.
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="Component.SetState"/> only marks its component and asks for a frame. The renders
/// themselves happen at the start of the next frame any host draws - see
/// <see cref="UiHost.AddFrameStartingHandler"/> - so a handler that changes a list five times renders
/// once, and the tree is touched once, instead of five times.
/// </para>
/// <para>
/// A frame drains in passes. Each pass takes a snapshot of the queue, renders what it finds, and then
/// the frame looks at the queue again, repeating until a pass does no work. A render that queues
/// another mount - assigning a reused component a new model, for example - therefore joins the same
/// frame instead of waiting for the next one.
/// </para>
/// <para>
/// A mount renders at most once per frame. If it is queued again after its turn has passed, it is left
/// in the queue for the next frame; a mount skipped for that reason does not count as work, so a pass
/// that only finds already-rendered mounts is where the frame stops.
/// </para>
/// <para>
/// The queue is process-wide because a mount can exist before any window holds it: a page builds its
/// components and mounts them while the window is still being assembled. Rendering is UI-thread work,
/// like everything else here, and a second window painting drains the same queue, which is why a mount
/// that has already been drained finds nothing to do.
/// </para>
/// </remarks>
internal static class RenderQueue
{
    private static readonly List<ComponentMount> Pending = [];
    private static readonly List<ComponentMount> Deferred = [];
    private static readonly HashSet<ComponentMount> RenderedThisFrame = [];
    private static bool _subscribed;
    private static bool _draining;

    /// <summary>Adds a mount to the next frame's batch.</summary>
    /// <param name="mount">The mount to render.</param>
    internal static void Enqueue(ComponentMount mount)
    {
        Subscribe();
        Pending.Add(mount);
    }

    /// <summary>Drops a mount that was disposed before its turn came.</summary>
    /// <param name="mount">The mount to forget.</param>
    internal static void Forget(ComponentMount mount)
    {
        Pending.Remove(mount);
        Deferred.Remove(mount);
        RenderedThisFrame.Remove(mount);
    }

    /// <summary>Records that a mount rendered during the frame being drained.</summary>
    /// <param name="mount">The mount that rendered.</param>
    internal static void RecordMountRender(ComponentMount mount)
    {
        if (_draining)
        {
            RenderedThisFrame.Add(mount);
        }
    }

    /// <summary>Renders everything queued, in passes, until a pass does no work.</summary>
    /// <remarks>
    /// <para>
    /// Each pass takes its batch before any render in it runs, because a render can dispose a mount
    /// that is still waiting its turn - a list that removes a row while both are queued. A disposed
    /// mount, and one whose controls are no longer in the control tree, renders nothing.
    /// </para>
    /// <para>
    /// A mount that already rendered during this frame is put aside for the next frame instead of
    /// rendering again. That skip is not work: it is why the loop can terminate when the only entries
    /// left are mounts that have had their turn.
    /// </para>
    /// <para>
    /// A render that throws is largely the mount's to handle - <see cref="ComponentMount"/> swaps in
    /// a red error label and reports to the same boundary below, so the failure is on screen and on
    /// record. What is left for here is a failure the mount cannot handle at all, such as the error
    /// label itself failing to mount: that goes to <see cref="Application.HandleNativeBoundary"/> and
    /// the rest of the batch still runs. Letting it out of here instead would strand every component
    /// behind it: they have already left the queue, and their pending flag makes the next
    /// <c>SetState</c> a no-op, so they would never render again.
    /// </para>
    /// </remarks>
    internal static void Drain()
    {
        if (_draining || Pending.Count == 0)
        {
            return;
        }

        _draining = true;
        RenderedThisFrame.Clear();
        Deferred.Clear();

        try
        {
            while (true)
            {
                var batch = Pending.ToArray();
                Pending.Clear();

                var didWork = false;
                int next = 0;

                try
                {
                    for (; next < batch.Length; next++)
                    {
                        var mount = batch[next];

                        if (RenderedThisFrame.Contains(mount))
                        {
                            Deferred.Add(mount);
                            continue;
                        }

                        bool rendered;

                        try
                        {
                            rendered = mount.RenderQueued();
                        }
                        catch (Exception exception)
                        {
                            // The mount cleared its pending flag and tried to render before throwing,
                            // so it still counts as this frame's one render.
                            rendered = true;
                            Application.HandleNativeBoundary(exception);
                        }

                        if (rendered)
                        {
                            RenderedThisFrame.Add(mount);
                            didWork = true;
                        }
                    }
                }
                finally
                {
                    // If a boundary chose to rethrow, the mounts the loop never reached are still
                    // marked pending, so they have to go back on the queue or the flag would keep
                    // them off it.
                    for (int i = next + 1; i < batch.Length; i++)
                    {
                        Pending.Add(batch[i]);
                    }
                }

                if (!didWork)
                {
                    break;
                }
            }
        }
        finally
        {
            // Mounts skipped because they already rendered this frame belong to the next frame.
            if (Deferred.Count > 0)
            {
                Pending.AddRange(Deferred);
                Deferred.Clear();
            }

            RenderedThisFrame.Clear();
            _draining = false;
        }
    }

    /// <summary>
    /// Subscribes to the frame the first time something is queued, and stays subscribed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The subscription is never removed, and the alternative was measured rather than assumed. A frame
    /// with this handler registered and nothing to do costs the same as one without it to within the
    /// noise of the measurement: the handler is one delegate call and an integer compare, around three
    /// nanoseconds against a frame that costs five thousand for an empty 200x150 panel.
    /// </para>
    /// <para>
    /// Unsubscribing when the queue empties costs far more than that saves. One subscription and one
    /// removal per frame - which is what a component that changes state on most frames would cause -
    /// measured four hundred nanoseconds a frame, an order of magnitude more than the whole idle check,
    /// and allocates a handler token each time. A frame also only happens when something invalidated, so
    /// a window that is not drawing anything pays nothing at all - and one that is drawing a blinking
    /// caret pays about three nanoseconds for it.
    /// </para>
    /// </remarks>
    private static void Subscribe()
    {
        if (_subscribed)
        {
            return;
        }

        _subscribed = true;
        UiHost.AddFrameStartingHandler(OnFrameStarting);
    }

    private static void OnFrameStarting(UiHost host) => Drain();
}
