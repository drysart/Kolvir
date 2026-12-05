namespace Kolvir.Feature.Automation;

/// <summary>
/// Whether one half of <c>native</c> can run right now, and why not when it cannot.
/// </summary>
/// <remarks>
/// <para>
/// <b>The two halves fail separately on macOS, so they are reported separately.</b> Input needs
/// Accessibility and a capture needs Screen Recording, they are two rows in two different System
/// Settings panes, and a person who grants one and not the other has a build that can post a click but
/// cannot take a picture of the result. A single "native is unavailable" bit would tell that person
/// nothing about which pane to open.
/// </para>
/// <para>
/// On Windows and Linux both halves share one answer, because both are the same facility there; the
/// shape is the same either way so a client reads one field.
/// </para>
/// </remarks>
internal readonly record struct NativeFacet(bool Available, string? Reason)
{
    /// <summary>This half can run: the platform implements it and every permission it needs is granted.</summary>
    public static NativeFacet Yes => new(true, null);

    /// <summary>This half cannot run, and <paramref name="reason"/> names what is missing and where to grant it.</summary>
    public static NativeFacet No(string reason) => new(false, reason);
}

/// <summary>
/// What <c>native</c> can do in this build, for input and for screenshots separately.
/// </summary>
/// <remarks>
/// <para>
/// <b>Its whole purpose is that a client decides before it asks.</b> <c>hello</c> publishes this, so a
/// script learns that a build can post input but cannot capture - the macOS case where Accessibility is
/// granted and Screen Recording is not - without sending a request that fails and without guessing from
/// a black PNG. The refusal a <c>native</c> request gets carries the same sentence, so the answer a
/// client read at the handshake and the answer it gets on the wire cannot disagree.
/// </para>
/// <para>
/// <b>It is not the same question as <see cref="IPlatformInput.Supported"/>.</b> That says whether this
/// platform has a native path at all - false on Linux, where no request can succeed whatever is
/// granted, which is <c>mode_not_supported</c>. This says whether the path this platform does have can
/// run now, which is the permission question, and its refusal is <c>native_unavailable</c> so a client
/// can tell "not here" from "not yet".
/// </para>
/// </remarks>
internal readonly record struct NativeAvailability(NativeFacet Input, NativeFacet Screenshots)
{
    /// <summary>Both halves can run, which is what the <c>native</c> block's own <c>available</c> means.</summary>
    public bool Available => Input.Available && Screenshots.Available;

    /// <summary>One answer for both halves, for a platform where they share a facility.</summary>
    public static NativeAvailability Both(bool available, string? reason) =>
        available ? new(NativeFacet.Yes, NativeFacet.Yes) : new(NativeFacet.No(reason!), NativeFacet.No(reason!));

    /// <summary>
    /// Why <c>native</c> cannot be performed, or null when it can.
    /// </summary>
    /// <remarks>
    /// When the halves differ, the missing one's sentence is the answer, because that is the obstacle
    /// the request would hit. When both are missing their sentences are joined, unless they are the same
    /// sentence - a platform whose two halves share a reason should not say it twice.
    /// </remarks>
    public string? Reason
    {
        get
        {
            if (Available)
            {
                return null;
            }

            if (Input.Available)
            {
                return Screenshots.Reason;
            }

            if (Screenshots.Available)
            {
                return Input.Reason;
            }

            return string.Equals(Input.Reason, Screenshots.Reason, StringComparison.Ordinal)
                ? Input.Reason
                : $"{Input.Reason} {Screenshots.Reason}";
        }
    }
}
