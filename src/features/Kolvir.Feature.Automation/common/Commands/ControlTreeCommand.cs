using System.Text.Json;

namespace Kolvir.Feature.Automation;

/// <summary>
/// <c>tree</c>: the control tree under a window or a control.
/// </summary>
/// <remarks>
/// <para>
/// Every node carries an id, its <c>Name</c>, its type, its rectangle in the window's coordinates and
/// in its parent's, the three effective state flags, and its children. The two rectangles are both
/// reported because they answer different questions: <c>parentBounds</c> is what the control stores and
/// what a layout bug is usually about, and <c>bounds</c> is what a script needs to point at a pixel.
/// </para>
/// <para>
/// <b>The walk is bounded twice</b> - by the depth the request asks for and by a node cap - so one
/// request cannot produce an unbounded reply from a tree whose size the application decides. When a
/// bound stops the walk the reply says <c>truncated</c>, because half a tree that looks like a whole one
/// is worse than a tree that admits it is halved.
/// </para>
/// </remarks>
internal static class ControlTreeCommand
{
    internal const string Name = "tree";

    internal static void Handle(CommandContext context, JsonElement request, Utf8JsonWriter result)
    {
        int depth = ReadDepth(request);
        bool byControl = request.TryGetProperty("control", out _);
        Control root;
        string? windowId = null;
        string? controlId = null;

        if (byControl)
        {
            root = ControlAddress.Resolve(context, request, out string id);
            controlId = id;

            // A tree reports positions in window coordinates, and a control that is not in a tree has
            // no window to be positioned against. Refused precisely rather than answered with zeros.
            ControlAddress.RequireAttached(
                context,
                root,
                "`tree` reports positions in window coordinates");
        }
        else
        {
            Window window = WindowAddress.Resolve(context, request, out string id);
            windowId = id;
            root = UiThread.Read(context.Application, () => ControlAddress.RootOf(window));
        }

        ControlNodeSnapshot snapshot = UiThread.Read(
            context.Application,
            () => ControlTree.Take(context.Controls, root, depth));

        (int nodes, bool truncated) = Count(snapshot);

        result.WriteStartObject();

        if (windowId is not null)
        {
            result.WriteString("window", windowId);
        }

        if (controlId is not null)
        {
            result.WriteString("control", controlId);
        }

        result.WriteNumber("depth", depth);
        result.WriteNumber("nodes", nodes);
        result.WriteBoolean("truncated", truncated);
        result.WritePropertyName("root");
        ControlJson.WriteNode(result, snapshot);
        result.WriteEndObject();
    }

    private static (int Nodes, bool Truncated) Count(ControlNodeSnapshot root)
    {
        int nodes = 0;
        bool truncated = false;
        var pending = new Stack<ControlNodeSnapshot>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            ControlNodeSnapshot node = pending.Pop();
            nodes++;

            if (node.Children.Count < node.ChildCount)
            {
                truncated = true;
            }

            foreach (ControlNodeSnapshot child in node.Children)
            {
                pending.Push(child);
            }
        }

        return (nodes, truncated);
    }

    private static int ReadDepth(JsonElement request)
    {
        if (!request.TryGetProperty("depth", out JsonElement element) || element.ValueKind == JsonValueKind.Null)
        {
            return ControlTree.DefaultDepth;
        }

        if (element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt32(out int depth)
            || depth < 0)
        {
            throw new AutomationCommandException(
                AutomationErrorCodes.InvalidRequest,
                "\"depth\" is a whole number of levels, zero or greater. Zero describes the root and no children.");
        }

        return Math.Min(depth, ControlTree.MaximumDepth);
    }
}
