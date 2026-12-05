using SkiaSharp;

namespace Kolvir.Feature.Automation;

/// <summary>
/// Paints a window's control tree into a bitmap of its own, for the case where the platform will
/// never paint it: a minimised, hidden or otherwise unpaintable window.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists.</b> A script that minimizes a window and then changes a control has done
/// everything right, and the next <c>sync</c> would wait out its whole timeout: a minimised window
/// gets no paint, and a platform whose frame clock is gated on visibility (Win32's is, on
/// <c>IsIconic</c> and <c>DWMWA_CLOAKED</c>) stops its clock as well. The change succeeded and the
/// answer said the application was too slow, which is the worst of both. This renders the tree
/// instead of waiting for one.
/// </para>
/// <para>
/// <b>It is built from the public API and nothing else.</b> <see cref="UiHost.SetClientSize"/>,
/// <see cref="UiHost.PerformLayout"/> and <see cref="UiHost.Paint"/> are all public, so a feature can
/// ask a host to draw into a canvas it owns without core growing a member for it and without a
/// backend being touched. What it paints is the tree as it is right now, at the size the window last
/// had.
/// </para>
/// <para>
/// <b>The size is the remembered one.</b> A minimised window can report no client size at all, and a
/// render at zero pixels is a blank image that looks like a bug in the application. Every size the
/// window reports while it is usable is therefore remembered - the last non-empty one wins - and
/// that is the size the bitmap has and the tree is arranged at. A window that has never reported a
/// size has nothing to render and is skipped; when no window can be rendered at all the caller
/// answers <see cref="AutomationErrorCodes.NoRenderSize"/> rather than handing back an empty image.
/// </para>
/// <para>
/// <b>Everything here is UI-thread only.</b> The server marshals to it; nothing calls these members
/// from a socket thread.
/// </para>
/// <para>
/// <b>What a forced frame is not.</b> It does not present: the pixels go into a bitmap this feature
/// owns and are never given to the platform, so nothing appears on a display and nothing reaches the
/// compositor. It does not advance animation time either - animations advance on frame-clock ticks,
/// and a paused clock stays paused, so a forced frame paints an animation at whatever phase it was
/// frozen at.
/// </para>
/// <para>
/// <b>It does pass through the application's own paint path.</b> <see cref="UiHost.Paint"/> is the
/// single entry point a backend uses, and it increments <see cref="UiHost.FrameCount"/> and raises
/// the host's frame-painted handlers from every canvas, this one included - there is no way to paint
/// the tree without that happening, short of a core change this feature deliberately does not ask
/// for. A forced frame therefore does count as a frame to anything watching the host, which is worth
/// knowing before a handler that looks for a present is attached to one.
/// </para>
/// </remarks>
internal sealed class ForcedRenderer
{
    private readonly Application _application;
    private readonly object _gate = new();
    private readonly Dictionary<Window, TrackedWindow> _windows = [];

    public ForcedRenderer(Application application)
    {
        ArgumentNullException.ThrowIfNull(application);

        _application = application;
    }

    /// <summary>
    /// Starts remembering <paramref name="window"/>'s size and counting it as a window a forced
    /// frame can render. Idempotent.
    /// </summary>
    public void Observe(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        lock (_gate)
        {
            if (_windows.ContainsKey(window))
            {
                return;
            }

            var tracked = new TrackedWindow();
            tracked.Record(window.ClientSize);
            tracked.Token = window.AddClientSizeChangedHandler(_ => RememberSize(window));
            _windows[window] = tracked;
        }
    }

    /// <summary>Stops tracking <paramref name="window"/>, which is what a closed window gets.</summary>
    public void Release(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        TrackedWindow? tracked;

        lock (_gate)
        {
            _windows.Remove(window, out tracked);
        }

        tracked?.Token?.Dispose();
    }

    /// <summary>Stops tracking every window, which is what a server being disposed gets.</summary>
    /// <remarks>
    /// The tokens are released rather than left to the window backends: a size change after the
    /// server has stopped is nothing the server needs to hear, and a live token would keep it alive
    /// for as long as the window is.
    /// </remarks>
    public void ReleaseAll()
    {
        List<TrackedWindow> tracked;

        lock (_gate)
        {
            tracked = [.. _windows.Values];
            _windows.Clear();
        }

        foreach (TrackedWindow window in tracked)
        {
            window.Token?.Dispose();
        }
    }

    /// <summary>
    /// True when at least one window is in a state where the platform would paint it.
    /// </summary>
    /// <remarks>
    /// The test is <see cref="Window.IsShown"/> and not minimised. It cannot see everything a
    /// compositor can - a window on another virtual desktop is cloaked rather than hidden, and the
    /// window model has no way to ask - so a window that is shown, unminimised and still not being
    /// presented is the one case that waits and then reports
    /// <see cref="AutomationErrorCodes.SyncTimeout"/>, which is the honest answer for it.
    /// </remarks>
    public bool AnyWindowCanPaint()
    {
        foreach (Window window in _application.Windows)
        {
            if (CanPaint(window))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Paints every window that has a size to paint at, and returns the frames it produced.
    /// </summary>
    /// <remarks>
    /// The caller owns every bitmap in the result and must dispose them. A window that has never had
    /// a non-empty client size is skipped rather than rendered blank, so an empty result means
    /// nothing could be rendered - which the caller turns into an error rather than an empty picture.
    /// Windows the server has not been told about are picked up here rather than refused, because a
    /// window that exists is a window the application would paint if it could.
    /// </remarks>
    public List<ForcedFrame> RenderAll()
    {
        foreach (Window window in _application.Windows)
        {
            Observe(window);
        }

        List<(Window Window, SKSize Size)> plan;

        lock (_gate)
        {
            plan = [];

            foreach (KeyValuePair<Window, TrackedWindow> entry in _windows)
            {
                if (!entry.Key.IsClosed
                    && entry.Value.Size is { } size
                    && size.Width > 0f
                    && size.Height > 0f)
                {
                    plan.Add((entry.Key, size));
                }
            }
        }

        var frames = new List<ForcedFrame>(plan.Count);

        foreach ((Window window, SKSize size) in plan)
        {
            ForcedFrame? frame = Render(window, size);

            if (frame is not null)
            {
                frames.Add(frame);
            }
        }

        return frames;
    }

    private static bool CanPaint(Window window) =>
        !window.IsClosed && window.IsShown && window.State != WindowState.Minimized;

    private void RememberSize(Window window)
    {
        lock (_gate)
        {
            if (_windows.TryGetValue(window, out TrackedWindow? tracked))
            {
                tracked.Record(window.ClientSize);
            }
        }
    }

    /// <summary>Arrange at <paramref name="size"/>, paint into a bitmap of it, and put the host back.</summary>
    private static ForcedFrame? Render(Window window, SKSize size)
    {
        if (window.IsClosed)
        {
            return null;
        }

        UiHost host = window.Host;
        SKSize previous = host.ClientSize;

        var info = new SKImageInfo(
            Math.Max(1, (int)MathF.Round(size.Width)),
            Math.Max(1, (int)MathF.Round(size.Height)),
            SKColorType.Bgra8888,
            SKAlphaType.Premul);

        var bitmap = new SKBitmap(info);

        try
        {
            // The tree is arranged at the size the pixels are, because the window's own size may be
            // zero right now - that is the whole situation this exists for.
            host.SetClientSize(size.Width, size.Height);
            host.PerformLayout();

            using (var canvas = new SKCanvas(bitmap))
            {
                // full: paint everything, whatever happens to be invalidated. A window that has
                // been minimised for minutes has no dirty region worth speaking of.
                host.Paint(canvas, full: true);
                canvas.Flush();
            }

            return new ForcedFrame(window, size, bitmap);
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
        finally
        {
            // Put the host back the way it was: the forced render is a measurement, not a resize,
            // and the next real frame lays out again because SetClientSize asks for one.
            if (MathF.Abs(previous.Width - host.ClientSize.Width) > 0.01f
                || MathF.Abs(previous.Height - host.ClientSize.Height) > 0.01f)
            {
                host.SetClientSize(previous.Width, previous.Height);
            }
        }
    }

    /// <summary>One watched window: the size to render at, and the token that watches it.</summary>
    private sealed class TrackedWindow
    {
        /// <summary>The last non-empty client size the window reported.</summary>
        public SKSize? Size { get; private set; }

        public IDisposable? Token { get; set; }

        /// <summary>Remembers a size, ignoring the empty one a minimised window reports.</summary>
        public void Record(SKSize size)
        {
            if (size.Width > 0f && size.Height > 0f)
            {
                Size = size;
            }
        }
    }
}
