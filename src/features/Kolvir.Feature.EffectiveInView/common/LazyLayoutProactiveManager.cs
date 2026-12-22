namespace Kolvir.Feature.InView;

/// <summary>
/// Brings opted-in lazy wrappers live while the application is idle, walking each window's control
/// tree in order for as long as no other UI work becomes pending.
/// </summary>
/// <remarks>
/// <para>
/// A wrapper joins this queue when <see cref="LazyLayout.ProactiveLayout"/> is turned on before it
/// is live, and leaves when it becomes live, opts out, or is disposed. A wrapper whose tree is not
/// attached yet is remembered, and the first measure or layout pass that attaches it asks the
/// application for the idle pass that will pick it up.
/// </para>
/// <para>
/// An idle pass walks the trees in order and makes wrappers live until <see cref="Application.IsWorkPending"/>
/// reports work, then lays out each host that had a wrapper made live once, applying all of their
/// real sizes in one pass. Host invalidations raised by the pass are held until it ends so the pass
/// only yields to work it did not itself create. The paint and follow-up rendering are left to the
/// next frame; any wrappers not reached are picked up by the next idle pass after that frame paints.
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
        var suspended = new List<(UiHost Host, Control Root)>();
        var touched = new List<UiHost>();
        var completed = false;
        UiHost? currentHost = null;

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

            // Hold every host's repaint and layout requests for the duration of the pass. A wrapper's
            // live transition, its handlers and the renders they queue are part of the batch, not
            // other work that should stop it; the backend, frame consumers and other windows still
            // report through IsWorkPending.
            foreach (var host in hosts)
            {
                if (host.Root is { } root)
                {
                    root.SuspendLayout();
                    suspended.Add((host, root));
                }
            }

            var stopped = false;

            try
            {
                foreach (var host in hosts)
                {
                    if (stopped || application.IsWorkPending)
                    {
                        stopped = true;
                        break;
                    }

                    if (!HasPending(host))
                    {
                        continue;
                    }

                    currentHost = host;

                    if (BringLive(host.Root, application, ref stopped))
                    {
                        touched.Add(host);
                    }

                    currentHost = null;
                }

                if (!stopped && application.IsWorkPending)
                {
                    stopped = true;
                }
            }
            finally
            {
                foreach (var (_, root) in suspended)
                {
                    root.ResumeLayout(false);
                }

                suspended.Clear();
            }

            foreach (var host in touched)
            {
                host.RequestLayout();

                if (!stopped)
                {
                    host.PerformLayout();
                }
            }

            completed = true;
        }
        catch
        {
            currentHost?.RequestLayout();
            throw;
        }
        finally
        {
            foreach (var (_, root) in suspended)
            {
                root.ResumeLayout(false);
            }

            if (!completed)
            {
                foreach (var host in touched)
                {
                    host.RequestLayout();
                }
            }

            _processing = false;
        }
    }

    private static bool HasPending(UiHost host)
    {
        foreach (var layout in Pending)
        {
            if (ReferenceEquals(layout.Host, host))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Brings reachable pending wrappers in the subtree live, in tree order, stopping as soon as
    /// other UI work is pending.
    /// </summary>
    /// <param name="control">The subtree root to walk.</param>
    /// <param name="application">The application the pass is running for.</param>
    /// <param name="stopped">Set when other work made the pass stop early.</param>
    /// <returns>True when at least one wrapper was brought live.</returns>
    private static bool BringLive(Control? control, Application application, ref bool stopped)
    {
        if (stopped || control is null || !control.EffectiveVisible)
        {
            return false;
        }

        if (application.IsWorkPending)
        {
            stopped = true;
            return false;
        }

        var brought = false;

        if (control is LazyLayout { IsLive: false } lazy)
        {
            if (!lazy.ProactiveLayout || lazy.Host is null || !Pending.Contains(lazy))
            {
                // A non-live wrapper defers its child out of the tree's passes, so a wrapper inside
                // it waits for the outer one to become live first.
                return false;
            }

            if (!lazy.BecomeLiveProactively())
            {
                return false;
            }

            brought = true;

            if (application.IsWorkPending)
            {
                stopped = true;
            }
        }

        if (stopped)
        {
            return brought;
        }

        var children = control.Controls;

        for (var i = 0; i < children.Count; i++)
        {
            if (BringLive(children[i], application, ref stopped))
            {
                brought = true;
            }

            if (stopped)
            {
                break;
            }
        }

        return brought;
    }
}
