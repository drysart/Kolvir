using System.Runtime.ExceptionServices;
using Kolvir;
using Kolvir.Backend.Headless;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Kolvir.Automation.Fixture;

/// <summary>
/// The headless backend, with a loop that keeps running instead of returning on its first frame.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="HeadlessApplicationBackend.Run"/> drains the queued work once and returns, which is
/// right for a render and wrong for a scripted session: the process has to stay alive between
/// requests. Pumping the same queue is what a platform loop does with its own messages, so this is
/// the headless equivalent rather than a different mechanism.
/// </para>
/// <para>
/// It is a copy of the demo's pump rather than a reference to it, because the demo is an application
/// and a fixture that depended on one would be measuring the demo. It is deliberately small: this is
/// the whole of what the fixture needs to be drivable.
/// </para>
/// </remarks>
internal sealed class PumpingHeadlessBackend : IApplicationBackend
{
    /// <summary>How long a scripted run may stay up with nobody closing it.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(10);

    private readonly HeadlessApplicationBackend _inner = new();

    // Work another thread asked for, waiting for the loop to run it. One consumer (this loop) and
    // several producers (every connection), so it is a lock around a queue rather than a
    // concurrent collection with no batch boundary.
    private readonly object _workGate = new();
    private readonly Queue<Action> _work = new();
    private Application? _application;
    private volatile bool _pumping;
    private volatile bool _pumped;

    public void Initialize(Application application)
    {
        ArgumentNullException.ThrowIfNull(application);

        _application = application;
        _inner.Initialize(application);
    }

    /// <summary>Pumps queued work until the application exits, then leaves it to the backend.</summary>
    public int Run()
    {
        DateTime deadline = DateTime.UtcNow + Budget;

        _pumping = true;

        try
        {
            while (DateTime.UtcNow < deadline && !(_application?.IsExiting ?? false))
            {
                _inner.DrainPending();
                RunQueuedWork();
                PaintDirtyWindows();

                if (_inner.PumpIdle())
                {
                    PaintDirtyWindows();
                }

                // The queue is drained on this thread and filled by timers and by whatever a command
                // queues, so a short wait is the difference between a busy spin and a loop. A headless
                // session has no work to do between requests, which is why this is not a frame cadence.
                Thread.Sleep(1);
            }
        }
        finally
        {
            _pumping = false;
            _pumped = true;

            // A caller that queued work in the instant before the loop ended is still waiting for it,
            // and this thread is the last one that can run it.
            RunQueuedWork();
        }

        // The final drain is the backend's own: it runs whatever the exit left behind and reports
        // the exit code the application settled on.
        return _inner.Run();
    }

    /// <summary>
    /// Paints every window that has been invalidated since the last frame.
    /// </summary>
    /// <remarks>
    /// A window on a desktop is painted because its platform asks it to be; a headless one has no
    /// compositor to ask. Without this, an application that never paints makes <c>sync</c> - and the
    /// frame a property write waits for - time out against a change that really happened. The pixels
    /// go nowhere, which is the point: a paint is what raises the handler the server counts.
    /// </remarks>
    private void PaintDirtyWindows()
    {
        if (_application is not { } application)
        {
            return;
        }

        foreach (Window window in application.Windows)
        {
            if (window.IsClosed || window.Backend is not HeadlessWindowBackend headless || !window.Host.IsUpdatePending)
            {
                continue;
            }

            SKSize size = headless.ClientSize;
            var info = new SKImageInfo(
                Math.Max(1, (int)MathF.Round(size.Width)),
                Math.Max(1, (int)MathF.Round(size.Height)),
                SKColorType.Bgra8888,
                SKAlphaType.Premul);

            using SKSurface surface = SKSurface.Create(info);
            headless.RenderTo(surface.Canvas);
        }
    }

    public bool TryClaimSingleInstance() => _inner.TryClaimSingleInstance();

    public IDisposable AddActivatedHandler(Action<object> handler) => _inner.AddActivatedHandler(handler);

    public void RemoveActivatedHandler(Action<object> handler) => _inner.RemoveActivatedHandler(handler);

    public IDisposable AddSecondInstanceHandler(Action<object, SecondInstanceEventArgs> handler) =>
        _inner.AddSecondInstanceHandler(handler);

    public void RemoveSecondInstanceHandler(Action<object, SecondInstanceEventArgs> handler) =>
        _inner.RemoveSecondInstanceHandler(handler);

    public void Quit(int exitCode) => _inner.Quit(exitCode);

    public void Invoke(Action action, bool synchronous)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (!synchronous || !_pumping || _pumped)
        {
            _inner.Invoke(action, synchronous);
            return;
        }

        ExceptionDispatchInfo? failure = null;
        using var finished = new ManualResetEventSlim(false);

        lock (_workGate)
        {
            if (!_pumping)
            {
                // The loop ended between the check above and here; inline is right again.
                _inner.Invoke(action, synchronous);
                return;
            }

            _work.Enqueue(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    // The action's exception belongs to the caller that asked for it, not to the loop.
                    failure = ExceptionDispatchInfo.Capture(ex);
                }
                finally
                {
                    finished.Set();
                }
            });
        }

        finished.Wait();
        failure?.Throw();
    }

    /// <summary>Runs the work other threads queued, in the order they queued it.</summary>
    private void RunQueuedWork()
    {
        while (true)
        {
            Action work;

            lock (_workGate)
            {
                if (_work.Count == 0)
                {
                    return;
                }

                work = _work.Dequeue();
            }

            work();
        }
    }

    public bool HasPendingWork
    {
        get
        {
            lock (_workGate)
            {
                if (_work.Count > 0)
                {
                    return true;
                }
            }

            return _inner.HasPendingWork;
        }
    }

    public IWindowBackend CreateWindow(Window window) => _inner.CreateWindow(window);

    public ITimerBackend CreateTimer(Action tick) => _inner.CreateTimer(tick);

    public void RegisterServices(IServiceCollection services) => _inner.RegisterServices(services);

    public IReadOnlyList<Screen> GetScreens() => _inner.GetScreens();

    public void Shutdown() => _inner.Shutdown();

    public void RunApplicationHooks(ApplicationPhase phase, Application application) =>
        _inner.RunApplicationHooks(phase, application);
}
