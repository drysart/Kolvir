using System.Runtime.CompilerServices;
using Kolvir.Feature.InView;
using Microsoft.Extensions.DependencyInjection;

using Residency = Kolvir.ImageResidency;

namespace Kolvir.Feature.ImageResidency;

/// <summary>
/// Process-wide residency policy over managed <see cref="Image"/> controls: effective-in-view idle
/// release and the decoded/encoded byte budgets.
/// </summary>
/// <remarks>
/// <para>
/// The core <see cref="Image"/> already releases reloadable pixels when it is not displayed. This
/// manager adds the two things the control cannot answer on its own: whether the image is actually
/// on screen after scrolling, clipping and occlusion - EffectiveInView - and a ceiling across all
/// managed images instead of one control's own choice.
/// </para>
/// <para>
/// Controls are discovered automatically as their hosts complete layout passes, because
/// <c>AddImageResidency</c> installs one process-wide layout hook and resolves the manager
/// from the host's services. A tree that is never hosted, or a test that drives a control directly,
/// can register it with <see cref="Manage"/>.
/// </para>
/// <para>
/// Everything here is UI-thread state, like the control tree. An image outside the viewport is
/// treated as invisible: after its own <see cref="Image.IdleReleaseTimeout"/> it asks the image to
/// release its decoded pixels, and it is the first candidate when a budget is exceeded. On returning
/// to view it asks the control to repaint, which is what makes a Full-mode source retrieve its
/// pixels again or a DisplaySize control rebuild its proxy.
/// </para>
/// </remarks>
public sealed class ImageResidencyManager
{
    private static IDisposable? _discovery;

    private readonly ImageResidencyOptions _options;
    private readonly ConditionalWeakTable<Image, TrackedImage> _tracked = new();
    private readonly List<WeakReference<Image>> _known = [];
    private long _sequence;
    private bool _updateScheduled;

    /// <summary>Creates the manager over the given budgets.</summary>
    /// <param name="options">The budgets to enforce.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public ImageResidencyManager(ImageResidencyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>
    /// Starts managing an image control. Idempotent; a control may also be discovered from its
    /// host's layout pass.
    /// </summary>
    /// <param name="image">The control to manage.</param>
    /// <exception cref="ArgumentNullException"><paramref name="image"/> is null.</exception>
    public void Manage(Image image)
    {
        ArgumentNullException.ThrowIfNull(image);

        if (_tracked.TryGetValue(image, out _))
        {
            return;
        }

        var state = new TrackedImage(this, image);
        _tracked.Add(image, state);
        _known.Add(new WeakReference<Image>(image));
        state.Refresh();
    }

    /// <summary>
    /// Releases pixels until the configured decoded and encoded budgets are met or nothing further
    /// can be released.
    /// </summary>
    /// <remarks>
    /// Images are considered least-recently-visible first, with off-screen images ahead of on-screen
    /// ones. Decoded pixels are released before retained encoded data; an image whose only recipe is
    /// its encoded data keeps that data unless another recipe remains. One-shot sources report
    /// <see cref="ImageData.CanReload"/> false and are never candidates.
    /// </remarks>
    public void EnforceBudget()
    {
        List<TrackedImage> states = Snapshot();

        long decoded = 0;
        long encoded = 0;

        foreach (TrackedImage state in states)
        {
            if (state.Image.Source is { } source)
            {
                decoded += source.DecodedByteSize;
                encoded += source.EncodedByteSize;
            }
        }

        if (_options.MaxDecodedBytes > 0 && decoded > _options.MaxDecodedBytes)
        {
            foreach (TrackedImage state in states)
            {
                if (decoded <= _options.MaxDecodedBytes)
                {
                    break;
                }

                if (state.Image.Source is not { CanReload: true, Residency: Residency.Decoded } source)
                {
                    continue;
                }

                long before = source.DecodedByteSize;

                if (state.Image.ReleaseResidency())
                {
                    decoded -= before - source.DecodedByteSize;
                    encoded += source.EncodedByteSize;
                }
            }
        }

        if (_options.MaxEncodedBytes > 0 && encoded > _options.MaxEncodedBytes)
        {
            foreach (TrackedImage state in states)
            {
                if (encoded <= _options.MaxEncodedBytes)
                {
                    break;
                }

                if (state.Image.Source is not { Residency: Residency.Encoded } source)
                {
                    continue;
                }

                long before = source.EncodedByteSize;

                if (source.ReleaseEncodedData())
                {
                    encoded -= before;
                }
            }
        }
    }

    /// <summary>Installs the one layout hook that discovers controls and feeds the manager.</summary>
    internal static void EnsureDiscovery()
    {
        _discovery ??= UiHost.AddLayoutCompletedHandler(static host => Discover(host));
    }

    internal long NextSequence() => ++_sequence;

    private static void Discover(UiHost host)
    {
        if (host.Root?.Services?.GetService<ImageResidencyManager>() is ImageResidencyManager manager)
        {
            manager.OnHostLayoutCompleted(host);
        }
    }

    private void OnHostLayoutCompleted(UiHost host)
    {
        Walk(host.Root);

        foreach (Control overlay in host.Overlays)
        {
            Walk(overlay);
        }

        // EffectiveInView computes the pass's answers in its own layout-completed handler, which
        // runs after this one on a first pass. The refresh and the budget therefore run on the next
        // turn of the loop, once every handler for the pass has run and the answers are settled.
        ScheduleUpdate(host);
    }

    private void ScheduleUpdate(UiHost host)
    {
        if (_updateScheduled)
        {
            return;
        }

        Application? application = host.Window?.Application ?? Application.Current;

        if (application is null)
        {
            UpdateStatesAndBudget();
            return;
        }

        _updateScheduled = true;
        application.BeginInvoke(() =>
        {
            _updateScheduled = false;
            UpdateStatesAndBudget();
        });
    }

    private void UpdateStatesAndBudget()
    {
        foreach (TrackedImage state in Snapshot())
        {
            state.Refresh();
        }

        EnforceBudget();
    }

    private void Walk(Control? control)
    {
        if (control is null)
        {
            return;
        }

        if (control is Image image)
        {
            Manage(image);
        }

        foreach (Control child in control.Controls)
        {
            Walk(child);
        }
    }

    private List<TrackedImage> Snapshot()
    {
        _known.RemoveAll(static reference => !reference.TryGetTarget(out _));

        var states = new List<TrackedImage>(_known.Count);

        foreach (WeakReference<Image> reference in _known)
        {
            if (reference.TryGetTarget(out Image? image)
                && _tracked.TryGetValue(image, out TrackedImage? state)
                && !state.IsDisposed)
            {
                states.Add(state);
            }
        }

        // Least-recently-visible first, and off-screen images ahead of on-screen ones.
        states.Sort(static (left, right) =>
        {
            int byVisible = (left.IsVisible ? 1 : 0).CompareTo(right.IsVisible ? 1 : 0);
            return byVisible != 0 ? byVisible : left.LastSeen.CompareTo(right.LastSeen);
        });

        return states;
    }

    /// <summary>The per-control state: visibility, idle timer and the last time it was seen.</summary>
    private sealed class TrackedImage
    {
        private readonly ImageResidencyManager _manager;
        private readonly IDisposable _inViewSubscription;
        private readonly IDisposable _sourceSubscription;
        private readonly IDisposable _disposingSubscription;
        private Timer? _idleTimer;
        private bool _visible;
        private bool _initialized;
        private bool _disposed;

        internal TrackedImage(ImageResidencyManager manager, Image image)
        {
            _manager = manager;
            Image = image;
            _inViewSubscription = image.AddEffectiveInViewChangedHandler(OnEffectiveInViewChanged);
            _sourceSubscription = image.AddSourceChangedHandler(OnSourceChanged);
            _disposingSubscription = image.AddDisposingHandler(OnDisposing);
        }

        internal Image Image { get; }

        internal bool IsVisible => _visible;

        internal long LastSeen { get; private set; }

        internal bool IsDisposed => _disposed;

        internal void Refresh()
        {
            if (_disposed)
            {
                return;
            }

            bool visible = Image.EffectiveInView;

            if (!_initialized)
            {
                _initialized = true;
                _visible = visible;
                LastSeen = _manager.NextSequence();

                if (!_visible)
                {
                    ArmIdle();
                }

                return;
            }

            if (visible == _visible)
            {
                return;
            }

            _visible = visible;
            OnVisibilityChanged();
        }

        private void OnEffectiveInViewChanged(object sender)
        {
            if (_disposed)
            {
                return;
            }

            bool visible = Image.EffectiveInView;

            if (!_initialized)
            {
                _initialized = true;
                _visible = visible;
                LastSeen = _manager.NextSequence();

                if (!_visible)
                {
                    ArmIdle();
                }

                return;
            }

            if (visible != _visible)
            {
                _visible = visible;
                OnVisibilityChanged();
            }
        }

        private void OnVisibilityChanged()
        {
            if (_visible)
            {
                LastSeen = _manager.NextSequence();
                StopIdle();

                // A full-mode image that released its pixels has no frame until the control asks
                // for them again; the paint that follows is where that request is made.
                if (Image.Source is { Residency: not Residency.Decoded, CanReload: true })
                {
                    Image.Invalidate();
                }

                _manager.EnforceBudget();
            }
            else
            {
                ArmIdle();
                _manager.EnforceBudget();
            }
        }

        private void OnSourceChanged(object sender)
        {
            if (_disposed)
            {
                return;
            }

            LastSeen = _manager.NextSequence();

            if (_visible)
            {
                StopIdle();
            }
            else
            {
                ArmIdle();
            }

            _manager.EnforceBudget();
        }

        private void ArmIdle()
        {
            if (_visible
                || _disposed
                || Image.Source is not { CanReload: true, Residency: Residency.Decoded }
                || Image.IdleReleaseTimeout == Timeout.InfiniteTimeSpan)
            {
                StopIdle();
                return;
            }

            TimeSpan timeout = Image.IdleReleaseTimeout;

            if (_idleTimer is null)
            {
                _idleTimer = new Timer(timeout);
                _idleTimer.AddTickHandler(OnIdleTick);
            }
            else
            {
                _idleTimer.Interval = timeout;
            }

            _idleTimer.Start();
        }

        private void StopIdle() => _idleTimer?.Stop();

        private void OnIdleTick(object sender)
        {
            StopIdle();

            if (_disposed || _visible)
            {
                return;
            }

            if (Image.ReleaseResidency())
            {
                _manager.EnforceBudget();
            }
        }

        private void OnDisposing(object sender)
        {
            _disposed = true;
            StopIdle();
            _idleTimer?.RemoveTickHandler(OnIdleTick);
            _idleTimer?.Dispose();
            _idleTimer = null;
            _inViewSubscription.Dispose();
            _sourceSubscription.Dispose();
            _disposingSubscription.Dispose();
        }
    }
}
