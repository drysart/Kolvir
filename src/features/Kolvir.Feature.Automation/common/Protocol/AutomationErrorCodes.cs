namespace Kolvir.Feature.Automation;

/// <summary>
/// The machine-readable <c>error.code</c> values in protocol v1.
/// </summary>
/// <remarks>
/// A code is part of the protocol and never changes meaning: a client switches on it, and the
/// message beside it is for a person reading a log. Adding a code is a compatible change; renaming
/// one is not.
/// </remarks>
public static class AutomationErrorCodes
{
    /// <summary>
    /// The line was not a single JSON object. Two objects on one line, a truncated object and a line
    /// that is not JSON at all all answer this.
    /// </summary>
    public const string MalformedJson = "malformed_json";

    /// <summary>
    /// The request carried no usable <c>id</c>: it was missing, not a string, or a number that is
    /// not an integer.
    /// </summary>
    /// <remarks>
    /// Every request has an <c>id</c> and every response echoes it, so a request without one is
    /// refused rather than answered with a guess. The response carries <c>"id":null</c>, because
    /// there is nothing to echo.
    /// </remarks>
    public const string UnknownId = "unknown_id";

    /// <summary>The <c>cmd</c> named nothing this build implements.</summary>
    public const string UnknownCommand = "unknown_command";

    /// <summary>
    /// The line grew past <see cref="AutomationProtocol.MaxLineLength"/> before its newline.
    /// </summary>
    public const string LineTooLong = "line_too_long";

    /// <summary>
    /// A token was configured and this connection has not presented it yet.
    /// </summary>
    public const string NotAuthenticated = "not_authenticated";

    /// <summary>The <c>auth</c> request carried the wrong token, or no token at all.</summary>
    public const string AuthenticationFailed = "authentication_failed";

    /// <summary>The request is a well-formed object but its <c>cmd</c> or one of its arguments is unusable.</summary>
    public const string InvalidRequest = "invalid_request";

    /// <summary>No frame was painted within the timeout the request asked for.</summary>
    public const string SyncTimeout = "sync_timeout";

    /// <summary>The client asked for a protocol version this build does not speak.</summary>
    public const string UnsupportedProtocol = "unsupported_protocol";

    /// <summary>
    /// A request named a window that is not open, by an id that was never issued or by a title
    /// nothing has.
    /// </summary>
    /// <remarks>
    /// A window that has closed is not a window with a stale id: the id stops resolving, so a script
    /// that closed a window and asks about it again is told, rather than handed whatever window took
    /// its place in the application's list.
    /// </remarks>
    public const string UnknownWindow = "unknown_window";

    /// <summary>A request named two or more windows by one title.</summary>
    /// <remarks>
    /// Titles are the application's, not the protocol's: two windows may hold the same one. A
    /// request that names several is refused rather than resolved to the first, because silently
    /// driving the wrong window is the failure mode a UI test can least afford.
    /// </remarks>
    public const string AmbiguousWindow = "ambiguous_window";

    /// <summary>
    /// The request named an input mode this layer does not perform for that command - <c>native</c>
    /// for anything here.
    /// </summary>
    /// <remarks>
    /// Refused rather than approximated. A native window action goes through the window manager and
    /// produces different observable behaviour from the model-level one, so answering with the
    /// virtual action would hand a script a result it did not ask for.
    /// </remarks>
    public const string ModeNotSupported = "mode_not_supported";

    /// <summary>
    /// <c>window.action</c> named an action the public API has no way to perform.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="InvalidRequest"/> because the request is well formed and names a real
    /// action; what it cannot have is an implementation. The message says what to do instead.
    /// </remarks>
    public const string UnsupportedAction = "unsupported_action";

    /// <summary>
    /// The build was generated without control accessors, so no property or event can be reached.
    /// </summary>
    /// <remarks>
    /// This is the answer that makes the difference between "this property does not exist" and "this
    /// build cannot look" a fact a script can read. An application that passes no accessor set to
    /// <c>UseAutomation</c> gets this from every property command rather than an exception, and
    /// <c>hello</c> says the same thing before a command is attempted.
    /// </remarks>
    public const string NoAccessors = "no_accessors";

    /// <summary>A request named a control that is not in any window's tree, by id or by name.</summary>
    public const string UnknownControl = "unknown_control";

    /// <summary>A request named two or more controls by one name.</summary>
    /// <remarks>
    /// The same rule as <see cref="AmbiguousWindow"/>, for the same reason: the application may give
    /// two controls the same <c>Name</c>, and driving the wrong one silently is the failure a UI test
    /// can least afford.
    /// </remarks>
    public const string AmbiguousControl = "ambiguous_control";

    /// <summary>The accessor set has no property of that name on this control.</summary>
    public const string UnknownProperty = "unknown_property";

    /// <summary>The property exists and has no public setter.</summary>
    public const string PropertyNotWritable = "property_not_writable";

    /// <summary>
    /// The value cannot be converted to the property's type, or the property's type has no generated
    /// conversion at all.
    /// </summary>
    /// <remarks>
    /// A property whose type the generator cannot write is reported as <c>{"$unsupported":"TypeName"}</c>
    /// when read and refused with this code when written. It is never guessed and never silently
    /// dropped, because a property that quietly keeps its old value is the worst answer a test can get.
    /// </remarks>
    public const string UnsupportedValue = "unsupported_value";

    /// <summary>The accessor set has no event of that name on this control.</summary>
    public const string UnknownEvent = "unknown_event";

    /// <summary>
    /// The window cannot be driven or captured natively, though this build does perform the mode.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Distinct from <see cref="ModeNotSupported"/>, which is about the build and the platform: this one
    /// is about the window. A window on the headless backend has no native handle to send input to or
    /// to print; a minimised window has no client area to capture; a control inside a popup has no
    /// publicly available origin to turn its coordinates into a screen point. Each of those is a fact
    /// about this window rather than about the mode, and each message says which.
    /// </para>
    /// <para>
    /// Refused rather than approximated, for the same reason as everything else here: a native request
    /// answered by synthesizing at the Kolvir level would be a result from a different world than the
    /// one the script asked for.
    /// </para>
    /// </remarks>
    public const string NativeUnavailable = "native_unavailable";

    /// <summary>The command failed in a way it did not describe itself.</summary>
    /// <remarks>
    /// The message carries the exception's message, and the connection stays open: a command that
    /// throws is a bug in that command, not a reason to stop serving a client.
    /// </remarks>
    public const string InternalError = "internal_error";
}
