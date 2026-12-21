using Kolvir.Feature.InView;
using Microsoft.CodeAnalysis;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Feature.VirtualDom.Generators.Tests;

/// <summary>
/// The lazy layout control's child is a property slot, so a virtual-DOM node can describe the child
/// as any control node without the generator knowing about the feature.
/// </summary>
[TestClass]
public sealed class LazyLayoutNodeTests
{
    [TestMethod]
    public void AVNodeCanBeAssignedToTheLazyLayoutChildSlot()
    {
        var generated = VirtualDomCompiler.Build(
            [MetadataReference.CreateFromFile(typeof(LazyLayout).Assembly.Location)],
            """
            using Kolvir;
            using Kolvir.Feature.InView;
            using Kolvir.Feature.VirtualDom;

            namespace TestApp;

            [VirtualDom(typeof(LazyLayout))]
            [VirtualDom(typeof(Label))]
            internal partial class App;

            internal static class Use
            {
                internal static VLazyLayout Build() => new VLazyLayout
                {
                    Child = new VLabel { Text = "deferred" },
                };
            }
            """);

        Assert.IsEmpty(generated.Ids, string.Join("\n", generated.Ids));
        Assert.IsEmpty(generated.CompileErrors, string.Join("\n", generated.CompileErrors));

        var source = generated.Source;
        StringAssert.Contains(
            source,
            "public global::Kolvir.Feature.VirtualDom.IVNodeFor<global::Kolvir.Control>? Child",
            "the child property is a creating slot over Control, which every control node converts to");
        StringAssert.Contains(
            source,
            "VNodeSlot.Creating(_child.Value?.Node, static (owner, control) => ((global::Kolvir.Feature.InView.LazyLayout)owner).Child = (global::Kolvir.Control)control)",
            "and the reconciler creates the child control and assigns it to the wrapper");
    }

    [TestMethod]
    public void ASweepFindsTheLazyLayoutInTheFeatureAssembly()
    {
        var generated = VirtualDomCompiler.Build(
            [MetadataReference.CreateFromFile(typeof(LazyLayout).Assembly.Location)],
            """
            using Kolvir.Feature.InView;
            using Kolvir.Feature.VirtualDom;

            namespace TestApp;

            [VirtualDomAll]
            internal partial class All;

            internal static class Use
            {
                internal static VLazyLayout Build() => new VLazyLayout
                {
                    Child = new VLabel { Text = "deferred" },
                };
            }
            """);

        Assert.IsEmpty(generated.Ids, string.Join("\n", generated.Ids));
        Assert.IsEmpty(generated.CompileErrors, string.Join("\n", generated.CompileErrors));
        StringAssert.Contains(generated.Source, "sealed class VLazyLayout");
        StringAssert.Contains(generated.Source, "IVNodeFor<global::Kolvir.Control>? Child");
    }
}
