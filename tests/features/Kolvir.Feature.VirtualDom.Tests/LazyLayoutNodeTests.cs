using Kolvir;
using Kolvir.Backend.Headless;
using Kolvir.Feature.InView;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SkiaSharp;

namespace Kolvir.Feature.VirtualDom.Tests;

/// <summary>
/// A virtual-DOM node for the lazy layout control: its child is described by any control node,
/// created on the first render and patched in place on the next.
/// </summary>
[TestClass]
[TestCategory("VirtualDom")]
public sealed class LazyLayoutNodeTests
{
    [TestMethod]
    public void AChildNodeBecomesTheLazyLayoutsChildAndPatchesInPlace()
    {
        using var session = new LazySession(new VLazyLayout
        {
            Child = new VLabel { Text = "before" },
        });

        var wrapper = session.Wrapper;

        Assert.IsInstanceOfType<Label>(wrapper.Child, "the slot created the child control the node described");
        Assert.AreSame(wrapper, wrapper.Child!.Parent, "and the wrapper owns it");
        Assert.AreEqual(1, wrapper.Controls.Count, "it is the wrapper's single child");
        Assert.AreEqual("before", wrapper.Child.Text);

        var child = wrapper.Child;

        session.Update(new VLazyLayout
        {
            Child = new VLabel { Text = "after" },
        });

        Assert.AreSame(child, wrapper.Child, "an unchanged child node class patches the control the slot made");
        Assert.AreEqual("after", wrapper.Child!.Text);
        Assert.AreEqual(1, wrapper.Controls.Count);

        session.Update(new VLazyLayout());

        Assert.IsNull(wrapper.Child, "removing the slot clears the wrapper's child reference");
        Assert.AreEqual(0, wrapper.Controls.Count, "and takes the control off the wrapper");
    }

    [TestMethod]
    public void TheProactiveLayoutPropertyReachesTheControl()
    {
        using var session = new LazySession(new VLazyLayout
        {
            ProactiveLayout = true,
        });

        Assert.IsTrue(session.Wrapper.ProactiveLayout);
    }

    [TestMethod]
    public void TheLiveEventPropertiesReachTheControl()
    {
        int becoming = 0, became = 0, becomingIsLive = -1, becameIsLive = -1;

        using var session = new LazySession(new VLazyLayout
        {
            ProactiveLayout = true,
            SpeculativeSize = new SKSize(100f, 40f),
            BecomingLive = o =>
            {
                becoming++;
                becomingIsLive = ((LazyLayout)o).IsLive ? 1 : 0;
            },
            BecameLive = o =>
            {
                became++;
                becameIsLive = ((LazyLayout)o).IsLive ? 1 : 0;
            },
        });

        Assert.IsFalse(session.Wrapper.IsLive);

        Assert.IsTrue(((HeadlessApplicationBackend)session.Scene.Application.Backend).PumpIdle());
        Assert.IsTrue(session.Wrapper.IsLive);
        Assert.AreEqual(1, becoming);
        Assert.AreEqual(0, becomingIsLive);
        Assert.AreEqual(1, became);
        Assert.AreEqual(1, becameIsLive);
    }

    [TestMethod]
    public void ADifferentChildNodeReplacesTheChildControl()
    {
        using var session = new LazySession(new VLazyLayout
        {
            Child = new VLabel { Text = "label" },
        });

        var label = session.Wrapper.Child;

        session.Update(new VLazyLayout
        {
            Child = new VButton { Text = "button" },
        });

        Assert.IsInstanceOfType<Button>(session.Wrapper.Child, "a different child node type makes a new control");
        Assert.AreNotSame(label, session.Wrapper.Child);
        Assert.AreSame(session.Wrapper, session.Wrapper.Child!.Parent);
        Assert.AreEqual(1, session.Wrapper.Controls.Count);
    }

    private sealed class LazySession : IDisposable
    {
        private readonly Panel _host = new() { Dock = DockStyle.Fill };
        private readonly Scene _scene;
        private readonly MountHandle _mount;

        internal LazySession(VNode root)
        {
            _scene = Scene.Create(_host);
            _mount = VirtualDomRuntime.Mount(_host, root);
            Wrapper = (LazyLayout)_mount.Root!;
        }

        internal LazyLayout Wrapper { get; }

        internal Scene Scene => _scene;

        internal void Update(VNode root) => _mount.Update(root);

        public void Dispose()
        {
            _mount.Dispose();
            _scene.Dispose();
        }
    }
}
