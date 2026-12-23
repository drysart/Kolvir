using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Feature.VirtualDom.Generators.Tests;

/// <summary>
/// The order a generated node assigns its properties in, as declared by
/// <c>[PropertyAssignmentOrder]</c>.
/// </summary>
[TestClass]
public sealed class PropertyAssignmentOrderTests
{
    [TestMethod]
    public void PropertiesAreAssignedInOrderAndPositiveOrdersWaitForChildren()
    {
        var generated = VirtualDomCompiler.Build("""
            using Kolvir;
            using Kolvir.Feature.VirtualDom;

            namespace TestApp;

            public sealed class HostControl : Kolvir.Control
            {
                public int First { get; set; }

                [PropertyAssignmentOrder(-1)]
                public int Before { get; set; }

                [PropertyAssignmentOrder(2)]
                public int Late { get; set; }

                [PropertyAssignmentOrder(1)]
                public int SelectedIndex { get; set; }
            }

            [VirtualDom(typeof(HostControl))]
            internal partial class App;
            """);

        Assert.IsEmpty(generated.Ids, string.Join("\n", generated.Ids));
        Assert.IsEmpty(generated.CompileErrors, string.Join("\n", generated.CompileErrors));

        var source = generated.Source;
        var apply = Method(source, "public override void ApplyTo(global::Kolvir.Control control)");
        var applyAfter = Method(source, "public override void ApplyToAfterChildren(global::Kolvir.Control control)");
        var patch = Method(source, "public override void PatchFrom(global::Kolvir.Feature.VirtualDom.VNode previous, global::Kolvir.Control control)");
        var patchAfter = Method(source, "public override void PatchFromAfterChildren(global::Kolvir.Feature.VirtualDom.VNode previous, global::Kolvir.Control control)");

        int beforeApply = apply.IndexOf("target.Before = _before.Value;", StringComparison.Ordinal);
        int firstApply = apply.IndexOf("target.First = _first.Value;", StringComparison.Ordinal);
        Assert.IsTrue(beforeApply >= 0 && firstApply > beforeApply, "a negative order runs before the default order");
        Assert.IsFalse(apply.Contains("target.SelectedIndex =", StringComparison.Ordinal));
        Assert.IsFalse(apply.Contains("target.Late =", StringComparison.Ordinal));

        int selectedApply = applyAfter.IndexOf("target.SelectedIndex = _selectedIndex.Value;", StringComparison.Ordinal);
        int lateApply = applyAfter.IndexOf("target.Late = _late.Value;", StringComparison.Ordinal);
        Assert.IsTrue(selectedApply >= 0 && lateApply > selectedApply, "positive orders run after the children, in order");

        int beforePatch = patch.IndexOf("target.Before = _before.IsSpecified ?", StringComparison.Ordinal);
        int firstPatch = patch.IndexOf("target.First = _first.IsSpecified ?", StringComparison.Ordinal);
        Assert.IsTrue(beforePatch >= 0 && firstPatch > beforePatch, "the patch order follows the same rule");
        Assert.IsFalse(patch.Contains("target.SelectedIndex =", StringComparison.Ordinal));
        Assert.IsFalse(patch.Contains("target.Late =", StringComparison.Ordinal));

        int selectedPatch = patchAfter.IndexOf("target.SelectedIndex = _selectedIndex.IsSpecified ?", StringComparison.Ordinal);
        int latePatch = patchAfter.IndexOf("target.Late = _late.IsSpecified ?", StringComparison.Ordinal);
        Assert.IsTrue(selectedPatch >= 0 && latePatch > selectedPatch, "and its deferred half does too");
    }

    [TestMethod]
    public void ANodeWithoutAnOrderedPropertyEmitsNoDeferredOverrides()
    {
        var generated = VirtualDomCompiler.Build("""
            using Kolvir;
            using Kolvir.Feature.VirtualDom;

            namespace TestApp;

            public sealed class HostControl : Kolvir.Control
            {
                public int Count { get; set; }
            }

            [VirtualDom(typeof(HostControl))]
            internal partial class App;
            """);

        Assert.IsEmpty(generated.Ids, string.Join("\n", generated.Ids));
        Assert.IsEmpty(generated.CompileErrors, string.Join("\n", generated.CompileErrors));
        Assert.IsFalse(generated.Source.Contains("ApplyToAfterChildren", StringComparison.Ordinal));
        Assert.IsFalse(generated.Source.Contains("PatchFromAfterChildren", StringComparison.Ordinal));
    }

    [TestMethod]
    public void TabControlsSelectedIndexIsDeferredUntilAfterItsPagesExist()
    {
        var generated = VirtualDomCompiler.Build("""
            using Kolvir;
            using Kolvir.Feature.VirtualDom;

            namespace TestApp;

            [VirtualDom(typeof(TabControl))]
            internal partial class App;
            """);

        Assert.IsEmpty(generated.Ids, string.Join("\n", generated.Ids));
        Assert.IsEmpty(generated.CompileErrors, string.Join("\n", generated.CompileErrors));

        var source = generated.Source;
        var apply = Method(source, "public override void ApplyTo(global::Kolvir.Control control)");
        var applyAfter = Method(source, "public override void ApplyToAfterChildren(global::Kolvir.Control control)");

        Assert.IsFalse(apply.Contains("target.SelectedIndex =", StringComparison.Ordinal));
        StringAssert.Contains(applyAfter, "target.SelectedIndex = _selectedIndex.Value;");
    }

    private static string Method(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0, "the generated source does not contain " + signature);

        int open = source.IndexOf('{', start);
        Assert.IsTrue(open >= 0, signature + " has no body");

        int depth = 0;

        for (int index = open; index < source.Length; index++)
        {
            if (source[index] == '{')
            {
                depth++;
            }
            else if (source[index] == '}' && --depth == 0)
            {
                return source.Substring(open + 1, index - open - 1);
            }
        }

        Assert.Fail(signature + " has no closing brace");
        return string.Empty;
    }
}
