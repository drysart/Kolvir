namespace Kolvir.Feature.VirtualDom;

/// <summary>
/// A component's render failed, and the failure is already on screen as a red label.
/// </summary>
/// <remarks>
/// <para>
/// This wrapper exists only for the application's unhandled-exception boundary. A render failure
/// is shown where the tree belongs - see <see cref="RenderFailureNode"/> - and the component stays
/// mounted, so the next healthy render replaces the label. It is recoverable by construction,
/// which is why the library marks it handled:
/// <see cref="VirtualDomRuntime.EnsureRenderFailureHandled"/> registers the handler that does,
/// the first time a failure is reported. The application's own handlers still run, in registration
/// order, and see this wrapper with the original failure as its
/// <see cref="Exception.InnerException"/>.
/// </para>
/// <para>
/// It is internal: consumers meet it only as the exception their unhandled-exception handler is
/// handed, never as something they throw or catch themselves.
/// </para>
/// </remarks>
internal sealed class RenderFailureException(Exception innerException)
    : Exception($"The render of a component failed: {innerException.Message}", innerException)
{
    /// <summary>The failure the render - or applying its tree - actually failed with.</summary>
    public new Exception InnerException => base.InnerException!;

    /// <summary>The label showing this failure carries this message.</summary>
    public string FailureMessage => InnerException.Message;
}
