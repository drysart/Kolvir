namespace Kolvir;

/// <summary>
/// A sink that answers <em>whose</em> key a press or release is, rather than delivering it itself:
/// a popup or a menu that borrows the window's keyboard (**D25**).
/// </summary>
/// <remarks>
/// <para>
/// The row that names a key and the row that delivers it are separate on the ladder. A popup's tree
/// is a path of its own - the popup's content root down to the control it has focused - and that
/// path hangs inside the owner's host tiers and ahead of the owner's window tiers. The sink is asked
/// first, as it always was, but it now only says that the key belongs to this path; the host walks
/// the path, wraps it in the two hosts' tiers, and hands anything the popup declined to the window.
/// </para>
/// <para>
/// A sink also answers some keys itself - Escape belongs to the popup whether it closes on it or
/// not, Tab cycles its tree - and those answers are policy rather than transport. They are expressed
/// by <see cref="NamesPath"/> being false: the sink consumed the key and nothing is delivered
/// anywhere, which is what keeps the naming step from growing a second delivery route beside the
/// path.
/// </para>
/// <para>
/// A sink that does not implement this delivers for itself, which is what every sink outside the
/// popup layer does: it was offered the key, it answered, and nothing else has to happen. The
/// distinction is deliberately opt-in rather than a change to <see cref="IInputSink"/>, because a
/// sink written before this seam exists keeps working exactly as it did.
/// </para>
/// </remarks>
internal interface IInputPathSink : IInputSink
{
    /// <summary>
    /// Whether the press or release just offered to this sink is one it named a path for, rather
    /// than one it decided itself.
    /// </summary>
    /// <remarks>
    /// The host reads this immediately after asking the sink, so it describes the answer that was
    /// just given. False means the sink consumed the key - its own policy, or a nested popup taking
    /// it - and nothing is delivered.
    /// </remarks>
    bool NamesPath { get; }

    /// <summary>
    /// The host the named path lives in: the popup's own host when the platform gave the popup a
    /// surface, or the window's own host when it is drawn in the overlay layer.
    /// </summary>
    UiHost? PathHost { get; }

    /// <summary>
    /// The control inside that host's tree the key is aimed at - the popup's content root or one of
    /// its descendants - or null when the popup has nothing to aim at.
    /// </summary>
    Control? PathTarget { get; }
}
