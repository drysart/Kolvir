using Microsoft.Extensions.DependencyInjection;
using Kolvir.Backend.Headless;

namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// A timer that a test would notice, because nothing is supposed to ask for one any more.
/// </summary>
/// <remarks>
/// The null device used to keep its deadlines with a re-armed timer, and this backend existed to fire
/// it by hand. The port replaced that with a real render thread's clock, so a timer here means
/// something went back to counting time instead of rendering it - which the exception says.
/// </remarks>
internal sealed class InertTimerBackend : ITimerBackend
{
    public void Start(TimeSpan interval) =>
        throw new InvalidOperationException(
            "nothing in the audio feature schedules a timer any more: a silent device renders like any other");

    public void Stop()
    {
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// The headless application backend with one difference: a timer request is a failure.
/// Everything else is the headless backend's own behaviour.
/// </summary>
internal sealed class TestApplicationBackend : IApplicationBackend
{
    private readonly HeadlessApplicationBackend _inner = new();

    /// <summary>Runs the work the feature queued for the UI thread.</summary>
    public void Drain() => _inner.DrainPending();

    public void Initialize(Application application) => _inner.Initialize(application);

    public int Run() => _inner.Run();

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

    public ITimerBackend CreateTimer(Action tick) => new InertTimerBackend();

    public void RegisterServices(IServiceCollection services) => _inner.RegisterServices(services);

    public IReadOnlyList<Screen> GetScreens() => _inner.GetScreens();

    public void Shutdown() => _inner.Shutdown();

    public void RunApplicationHooks(ApplicationPhase phase, Application application) =>
        _inner.RunApplicationHooks(phase, application);
}