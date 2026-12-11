namespace Kolvir;

/// <summary>
/// Decides what a <see cref="Label"/> with <see cref="Label.AutoEllipsis"/> on actually displays
/// when its text does not fit the width it was arranged at.
/// </summary>
/// <param name="args">
/// The label's text and the room it has to fit, with <see cref="EllipsisEventArgs.MeasureWidth"/>
/// and <see cref="EllipsisEventArgs.Fits"/> to test a candidate shortening against that room.
/// </param>
/// <returns>
/// The string to display in place of the full text - a shortened version, normally ending (or
/// carrying, in the middle) an ellipsis, or the text itself to decline to shorten. Returning the
/// full text is allowed: it is clipped by the control's bounds like any other overlong text.
/// </returns>
/// <remarks>
/// The handler runs on the paint path, so it should be cheap and side-effect free: it is called
/// again on every repaint at the same size. The built-in shortening used when no handler is set
/// keeps the longest prefix that fits with an ellipsis appended.
/// </remarks>
public delegate string EllipsisHandler(EllipsisEventArgs args);
