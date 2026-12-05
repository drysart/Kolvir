using Kolvir;
using Kolvir.Backend.Headless;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Kolvir.Demo.App;

/// <summary>
/// The headless backend, with a loop that keeps running instead of returning on its first frame.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="HeadlessApplicationBackend.Run"/> drains the queued work once and returns, which is
/// exactly what a render wants - paint, write the file, exit - and exactly what a scripted session
/// cannot have: the process has to stay alive between requests, because the whole point of
/// <c>--automation-headless</c> is that something is out there to ask. Pumping the same queue is what
/// a platform loop does with its own messages, so this is the headless equivalent rather than a
/// different mechanism.
/// </para>
/// <para>
/// The loop ends when the application asks to exit, which is what a <c>window.action close</c> on the
/// last window does by itself through <see cref="Kolvir.ApplicationOptions.ShutdownMode"/>; and after
/// a long stop, so a run that nobody closes cannot hold a CI job until its timeout. Everything else -
/// the windows, the host, the services, the frame clock - is the real headless backend's.
/// </para>
/// </remarks>
internal sealed class PumpingHeadlessBackend : IApplicationBackend
{
    /// <summary>How long a scripted run may stay up with nobody closing it.</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(10);

    private readonly HeadlessApplicationBackend _inner = new();
    private Application? _application;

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

        while (DateTime.UtcNow < deadline && !(_application?.IsExiting ?? false))
        {
            _inner.DrainPending();
            PaintDirtyWindows();

            // The queue is drained on this thread and filled by timers and by whatever a command
            // queues, so a short wait is the difference between a busy spin and a loop. A headless
            // session has no work to do between requests, which is why this is not a frame cadence.
            Thread.Sleep(1);
        }

        // The final drain is the backend's own: it runs whatever the exit left behind and reports
        // the exit code the application settled on.
        return _inner.Run();
    }

    /// <summary>
    /// Paints every window that has been invalidated since the last frame.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A window on a desktop is painted because its platform asks it to be; a headless one has no
    /// compositor to ask, so <see cref="HeadlessWindowBackend"/> paints only when a caller renders
    /// it. That is fine for a render and wrong here, where an application that never paints makes
    /// <c>sync</c> - the one primitive every script above this layer depends on - time out against a
    /// change that really happened.
    /// </para>
    /// <para>
    /// So the pump does what a compositor would: when a window is dirty, paint it. The pixels go
    /// nowhere, which is the point - a paint is what raises the frame-painted handler the automation
    /// server counts, and nothing else in the run looks at the result. Nothing is painted when
    /// nothing changed, so an idle session costs one invalidation check per turn.
    /// </para>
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

    public void Invoke(Action action, bool synchronous) => _inner.Invoke(action, synchronous);

    public IWindowBackend CreateWindow(Window window) => _inner.CreateWindow(window);

    public ITimerBackend CreateTimer(Action tick) => _inner.CreateTimer(tick);

    public void RegisterServices(IServiceCollection services) => _inner.RegisterServices(services);

    public IReadOnlyList<Screen> GetScreens() => _inner.GetScreens();

    public void Shutdown() => _inner.Shutdown();

    public void RunApplicationHooks(ApplicationPhase phase, Application application) =>
        _inner.RunApplicationHooks(phase, application);
}
