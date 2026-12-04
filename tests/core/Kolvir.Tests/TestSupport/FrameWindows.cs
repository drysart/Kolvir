using Kolvir;

namespace Kolvir.Tests;

/// <summary>
/// Window scopes that offer a <see cref="FakeFrameRequestManager"/> to the windows a test names and
/// none to the others.
/// </summary>
/// <remarks>
/// The manager is resolved lazily, on the first <c>GetService</c> for that window's scope, so a test
/// can name a window after the scene has built it. A window that is not named answers null, which is
/// exactly what a backend without a frame facility answers - absence is the signal, and the fallback
/// timer is what proves it was heard.
/// </remarks>
internal sealed class FrameWindows
{
    private readonly Dictionary<Window, FakeFrameRequestManager> _managers = [];

    /// <summary>The options that put <see cref="Provide"/>d managers into the named windows.</summary>
    public ApplicationOptions Options(string applicationName) => new()
    {
        ApplicationName = applicationName,
        ConfigureServices = services => services.AddWindowScoped<IFrameRequestManager>(
            (window, _) => _managers.TryGetValue(window, out var manager) ? manager : null!),
    };

    /// <summary>Gives <paramref name="window"/> a frame clock and returns the fake that drives it.</summary>
    public FakeFrameRequestManager Provide(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);

        var manager = new FakeFrameRequestManager();
        _managers[window] = manager;
        return manager;
    }
}
