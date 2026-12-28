using SkiaSharp;

namespace Kolvir.Feature.DragDrop;

/// <summary>What an outbound drag should do next when the platform queries it.</summary>
public enum DragDropAction
{
    /// <summary>Keep dragging.</summary>
    Continue,

    /// <summary>Complete the drag as a drop at the current target.</summary>
    Drop,

    /// <summary>Cancel the drag.</summary>
    Cancel,
}

/// <summary>Arguments for <see cref="DragDropSourceOptions.QueryContinueDrag"/>.</summary>
public sealed class DragDropQueryContinueEventArgs
{
    internal DragDropQueryContinueEventArgs(
        Modifiers modifiers,
        bool escapePressed,
        DragDropEffects allowedEffects)
    {
        Modifiers = modifiers;
        EscapePressed = escapePressed;
        AllowedEffects = allowedEffects;
    }

    /// <summary>The modifier keys currently held.</summary>
    public Modifiers Modifiers { get; }

    /// <summary>True when Escape is pressed.</summary>
    public bool EscapePressed { get; }

    /// <summary>The effects the source allows for this drag.</summary>
    public DragDropEffects AllowedEffects { get; }
}

/// <summary>Arguments for <see cref="DragDropSourceOptions.GiveFeedback"/>.</summary>
public sealed class DragDropFeedbackEventArgs
{
    internal DragDropFeedbackEventArgs(
        DragDropEffects effect,
        SKPoint? location,
        Modifiers modifiers)
    {
        Effect = effect;
        Location = location;
        Modifiers = modifiers;
    }

    /// <summary>The effect currently proposed by the target, clamped to the allowed effects.</summary>
    public DragDropEffects Effect { get; }

    /// <summary>The pointer location when the platform provides one, in host logical coordinates.</summary>
    public SKPoint? Location { get; }

    /// <summary>The modifier keys currently held.</summary>
    public Modifiers Modifiers { get; }
}

/// <summary>Arguments for <see cref="DragDropSourceOptions.DragEnded"/>.</summary>
public sealed class DragDropEndedEventArgs
{
    internal DragDropEndedEventArgs(
        DragDropEffects effect,
        bool canceled,
        Exception? error)
    {
        Effect = effect;
        Canceled = canceled;
        Error = error;
    }

    /// <summary>The final effect performed by the receiver, or <see cref="DragDropEffects.None"/>.</summary>
    public DragDropEffects Effect { get; }

    /// <summary>True when the drag was canceled or refused rather than performed.</summary>
    public bool Canceled { get; }

    /// <summary>The terminal error, when the drag failed instead of completing normally.</summary>
    public Exception? Error { get; }
}
