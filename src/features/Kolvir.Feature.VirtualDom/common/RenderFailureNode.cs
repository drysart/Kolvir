using Kolvir;
using SkiaSharp;

namespace Kolvir.Feature.VirtualDom;

/// <summary>
/// What a component shows when its render fails: a <see cref="Label"/> naming the failure,
/// standing in for the tree the render was supposed to make.
/// </summary>
/// <remarks>
/// <para>
/// This library cannot use the generated <c>VLabel</c>: control nodes are generated into the
/// <em>application's</em> assembly, and this assembly has no manifest of its own. So the error gets
/// a hand-written node of its own, in the shape of <see cref="VFragment"/> but making a real
/// control instead of dissolving into its children.
/// </para>
/// <para>
/// It only ever sits at a component's root, where <see cref="MountHandle"/> swaps it in and out by
/// <see cref="NodeType"/>: a healthy later render replaces it, and another failure patches it, so
/// the label - and the place it occupies in its parent - stays put throughout.
/// </para>
/// </remarks>
internal sealed class RenderFailureNode(string message) : VNode
{
    private static readonly NodeType LabelNode = new(typeof(Label), () => new Label());

    /// <inheritdoc />
    public override NodeType NodeType => LabelNode;

    /// <summary>The message of the exception the render failed with.</summary>
    public string Message { get; } = message;

    /// <inheritdoc />
    public override void ApplyTo(Control control)
    {
        var label = (Label)control;
        label.Text = Message;
        label.WrapText = true;
        label.BackColor = SKColors.Red;
        label.ForeColor = SKColors.White;
    }

    /// <inheritdoc />
    public override void PatchFrom(VNode previous, Control control)
    {
        // Reached only when the previous render failed too (the reconciler matches nodes by their
        // NodeType instance), and the colours never vary with the message, so only the words change.
        if (previous is RenderFailureNode failure && failure.Message != Message)
        {
            ((Label)control).Text = Message;
        }
    }
}
