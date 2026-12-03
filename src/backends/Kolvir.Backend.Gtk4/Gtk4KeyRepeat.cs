namespace Kolvir.Backend.Gtk4;

/// <summary>
/// Works out whether a GTK4 key press is the platform repeating a key that is already held.
/// </summary>
/// <remarks>
/// <para>
/// GTK4 has no repeat flag to read. <c>GtkEventControllerKey</c>'s <c>key-pressed</c> signal carries a
/// key value, a key code and the modifier state, and none of the three says whether the press came
/// from the user or from the platform's own auto-repeat; the auto-repeat is generated above the
/// controller and is indistinguishable from a fresh press at this signal. So the flag is
/// <b>synthesised</b>: a press whose key value, key code and modifier state match the last press whose
/// release has not yet arrived is a repeat. The first press of a held key therefore answers false and
/// every one after it, up to the release, answers true - which is the same thing Windows and AppKit
/// report.
/// </para>
/// <para>
/// The comparison is on all three because that is exactly what "the same key held down again" means:
/// holding a modifier changes the state, so a key pressed, then released, then pressed again with the
/// modifier down is a fresh press, and a key held while Shift is added is a fresh press too. Nothing
/// is compared against a timer, because GTK's repeat delay and rate are its own and are never
/// delivered here.
/// </para>
/// <para>
/// One key is tracked, not a set: pressing B while A is still held makes B the tracked key, so A's
/// auto-repeat after that answers false. That is the cost of synthesising a flag the platform does not
/// have, and it is bounded - a chord that matters is a chord, whose keys the library reads as
/// modifiers rather than as routed presses.
/// </para>
/// <para>
/// This is a per-view value type used by value: a view holds one field and calls
/// <see cref="Track"/> on it. Two views never share one, so two windows repeating the same key at
/// once do not confuse each other.
/// </para>
/// </remarks>
internal struct Gtk4KeyRepeat
{
    private uint _keyval;
    private uint _keycode;
    private Gdk.ModifierType _state;
    private bool _held;

    /// <summary>
    /// Records a key press and answers whether it repeats the key currently held.
    /// </summary>
    /// <param name="keyval">The GDK key value the signal carried.</param>
    /// <param name="keycode">The hardware key code the signal carried; zero when GTK did not report one.</param>
    /// <param name="state">The modifier state the signal carried.</param>
    /// <returns>True when the same key is already down and its release has not arrived.</returns>
    public bool Track(uint keyval, uint keycode, Gdk.ModifierType state)
    {
        var isRepeat = _held && keyval == _keyval && keycode == _keycode && state == _state;

        _keyval = keyval;
        _keycode = keycode;
        _state = state;
        _held = true;

        return isRepeat;
    }

    /// <summary>
    /// Records a key release, ending the repeat for the key that was held.
    /// </summary>
    /// <param name="keyval">The GDK key value the release carried.</param>
    /// <remarks>
    /// A release for a different key is ignored rather than clearing the state: a press whose release
    /// was swallowed elsewhere - a key that opened a menu, whose release the menu took - must not make
    /// the next press of that key look like the first one when it is really the second.
    /// </remarks>
    public void Release(uint keyval)
    {
        if (_held && keyval == _keyval)
        {
            _held = false;
        }
    }

    /// <summary>
    /// Forgets the held key, for a view that is losing the keyboard: the release of a key pressed
    /// before the focus left is delivered somewhere else, so the next press here is the first.
    /// </summary>
    public void Reset() => _held = false;
}
