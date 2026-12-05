namespace Kolvir.Feature.Automation;

/// <summary>How the automation surface synthesizes input and takes screenshots.</summary>
/// <remarks>
/// The mode is chosen per application and reported by <c>hello</c>. The window layer reads it for
/// <c>window.action</c> - which performs the virtual action and refuses the native one - and the
/// input and screenshot layer is what acts on it for input itself.
/// </remarks>
public enum AutomationInputMode
{
    /// <summary>
    /// Input is synthesized at the Kolvir level and screenshots come from the control tree, so
    /// nothing has to be on screen, focused or visible for a script to run. This is the default.
    /// </summary>
    Virtual,

    /// <summary>
    /// Input is sent through the platform's own input queue and screenshots are taken of the
    /// window as the compositor shows it, so a run is as close to a person at the keyboard as it
    /// gets. It needs a desktop, a visible window and the platform's permission to synthesize input.
    /// </summary>
    Native,
}
