namespace Kolvir.Feature.InView;

/// <summary>
/// Brings opted-in lazy wrappers live while the application is idle, one wrapper per idle pass,
/// walking each window's control tree in order.
/// </summary>
/// <remarks>
/// <para>
/// A wrapper joins this queue when <see cref="LazyLayout.ProactiveLayout"/> is turned on before it
/// is live, and leaves when it becomes live, opts out, or is disposed. A wrapper whose tree is not
/// attached yet is remembered, and the first measure or layout pass that attaches it asks the
/// application for the idle pass that will pick it up.
/// </para>
/// <para>
/// Every idle pass makes at most one wrapper live and requests the layout frame that applies its
/// real size. The application asks for the next idle pass after that frame is painted and no work
/// is pending, so the UI settles between wrappers rather than paying for all of them in one frame.
/// </para>
/// </remarks>
internal static class LazyLayoutProactiveManager
{
    private static readonly HashSet<LazyLayout> Pending = [];
    private static IDisposable? _idleSubscription;
    private static Application? _subscribedApplication;
    private static bool _processing;

    /// <summary>Remembers a wrapper that has opted in but is not live yet.</summary>
    internal static void Register(LazyLayout layout)
    {
        if (!Pending.Add(layout))
        {
            return;
        }

        EnsureSubscribed(layout);
    }

    /// <summary>Drops a wrapper that became live, opted out, or was disposed.</summary>
    internal static void Unregister(LazyLayout layout)
    {
        if (!Pending.Remove(layout))
        {
            return;
        }

        if (Pending.Count == 0)
        {
            _idleSubscription?.Dispose();
            _idleSubscription = null;
            _subscribedApplication = null;
        }
    }

    /// <summary>
    /// Called when a pending wrapper takes part in a measure or layout pass. That is the first
    /// point its host and application are known if it opted in before being added to a tree.
    /// </summary>
    internal static void NoteAttached(LazyLayout layout)
    {
        if (Pending.Contains(layout))
        {
            EnsureSubscribed(layout);
        }
    }

    /// <summary>Clears process-wide state between tests.</summary>
    internal static void ResetForTests()
    {
        _idleSubscription?.Dispose();
        _idleSubscription = null;
        _subscribedApplication = null;
        Pending.Clear();
        _processing = false;
    }

    private static void EnsureSubscribed(LazyLayout layout)
    {
        var application = layout.Host?.Window?.Application ?? Application.Current;

        if (application is null)
        {
            return;
        }

        if (!ReferenceEquals(_subscribedApplication, application))
        {
            _idleSubscription?.Dispose();
            _subscribedApplication = application;
            _idleSubscription = application.AddIdleHandler(OnIdle);
        }

        application.RequestIdle();
    }

    private static void OnIdle(object sender)
    {
        if (_processing || sender is not Application application)
        {
            return;
        }

        _processing = true;

        try
        {
            var hosts = new List<UiHost>();
            var seen = new HashSet<UiHost>();

            foreach (var window in application.Windows)
            {
                if (seen.Add(window.Host))
                {
                    hosts.Add(window.Host);
                }
            }

            // A window can have a laid-out tree before it is shown (or a test can host a tree
            // without showing its window), so a pending wrapper's own host is also a starting point.
            foreach (var layout in Pending)
            {
                if (layout.Host is { } host && seen.Add(host))
                {
                    hosts.Add(host);
                }
            }

            foreach (var host in hosts)
            {
                if (FindFirst(host.Root) is { } candidate && candidate.BecomeLiveProactively())
                {
                    if (Pending.Count > 0)
                    {
                        application.RequestIdle();
                    }

                    return;
                }
            }
        }
        finally
        {
            _processing = false;
        }
    }

    private static LazyLayout? FindFirst(Control? control)
    {
        if (control is null || !control.EffectiveVisible)
        {
            return null;
        }

        if (control is LazyLayout { IsLive: false } lazy)
        {
            if (lazy.ProactiveLayout && lazy.Host is not null && Pending.Contains(lazy))
            {
                return lazy;
            }

            // A non-live wrapper defers its child out of the tree's passes, so a wrapper inside it
            // waits for the outer one to become live first.
            return null;
        }

        var children = control.Controls;

        for (var i = 0; i < children.Count; i++)
        {
            var found = FindFirst(children[i]);

            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }
}
