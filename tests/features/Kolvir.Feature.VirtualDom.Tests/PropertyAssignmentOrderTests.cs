using Kolvir;

namespace Kolvir.Feature.VirtualDom.Tests;

/// <summary>
/// Properties a node assigns after its children, which is what lets a render add a tab and select it
/// in the same pass.
/// </summary>
[TestClass]
[TestCategory("VirtualDom")]
public sealed class PropertyAssignmentOrderTests
{
    [TestMethod]
    public void ANewTabCanBeAddedAndSelectedInTheSameRender()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);

        using var mount = VirtualDomRuntime.Mount(host, new VTabControl
        {
            SelectedIndex = 1,
            Children =
            [
                new VTabPage { Text = "General" },
                new VTabPage { Text = "Appearance" },
            ],
        });

        var tabs = (TabControl)mount.Root!;

        Assert.AreEqual(2, tabs.TabPages.Count);
        Assert.AreEqual(1, tabs.SelectedIndex);
        Assert.AreEqual("Appearance", tabs.SelectedTab?.Text);
    }

    [TestMethod]
    public void SelectingTheNewlyAddedLastTabWorksOnAPatch()
    {
        var host = new Panel { Dock = DockStyle.Fill };
        using var scene = Scene.Create(host);

        using var mount = VirtualDomRuntime.Mount(host, new VTabControl
        {
            SelectedIndex = 0,
            Children =
            [
                new VTabPage { Text = "General" },
                new VTabPage { Text = "Appearance" },
            ],
        });

        var tabs = (TabControl)mount.Root!;

        mount.Update(new VTabControl
        {
            SelectedIndex = 2,
            Children =
            [
                new VTabPage { Text = "General" },
                new VTabPage { Text = "Appearance" },
                new VTabPage { Text = "Advanced" },
            ],
        });

        Assert.AreEqual(3, tabs.TabPages.Count);
        Assert.AreEqual(2, tabs.SelectedIndex);
        Assert.AreEqual("Advanced", tabs.SelectedTab?.Text);
    }
}
