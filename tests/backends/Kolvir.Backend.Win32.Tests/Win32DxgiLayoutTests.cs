using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The byte layout of the one DXGI structure whose fields are read out of a native call.
/// </summary>
/// <remarks>
/// <para>
/// <c>DXGI_ADAPTER_DESC1</c> carries a <c>LUID</c>, which is <c>DWORD LowPart; LONG HighPart</c> - four
/// bytes each. When the low half was declared as eight bytes the two halves and <c>Flags</c> each moved
/// four bytes later, while the structure's size stayed at 312 because the surplus came out of the
/// trailing padding. A size assertion passes on the broken layout, so what is pinned here is the offsets.
/// </para>
/// <para>
/// The type is internal to the backend and reached through the assembly's existing
/// <c>InternalsVisibleTo</c>; no visibility was widened for this test.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32DxgiLayoutTests
{
    private static readonly Type AdapterDesc1 = typeof(D3D12.DxgiAdapterDesc1);

    [TestMethod]
    public void AnAdapterDescriptionPutsTheLuidHalvesAndFlagsWhereDxgiWritesThem()
    {
        Assert.AreEqual(312, Marshal.SizeOf<D3D12.DxgiAdapterDesc1>(), "DXGI_ADAPTER_DESC1 is 312 bytes");
        Assert.AreEqual(296, OffsetOf("AdapterLuidLow"), "the LUID starts at 296");
        Assert.AreEqual(300, OffsetOf("AdapterLuidHigh"), "the high half follows four bytes of low half");
        Assert.AreEqual(304, OffsetOf("Flags"), "Flags follows the LUID, not DXGI's trailing padding");

        // The low half is four bytes wide exactly when the next field starts four bytes after it.
        Assert.AreEqual(
            4,
            OffsetOf("AdapterLuidHigh") - OffsetOf("AdapterLuidLow"),
            "the LUID's low half occupies four bytes at 296");
    }

    [TestMethod]
    public void AnAdapterDescriptionDeclaresTheLuidHalvesAtTheirNativeWidths()
    {
        Assert.AreEqual(typeof(uint), FieldType("AdapterLuidLow"), "LUID.LowPart is a DWORD, so four bytes, not eight");
        Assert.AreEqual(typeof(int), FieldType("AdapterLuidHigh"), "LUID.HighPart is a signed LONG, so four bytes");
        Assert.AreEqual(typeof(uint), FieldType("Flags"), "DXGI_ADAPTER_DESC1.Flags is a UINT");
    }

    private static int OffsetOf(string field) =>
        (int)Marshal.OffsetOf(AdapterDesc1, field)!;

    private static Type FieldType(string field) =>
        AdapterDesc1.GetField(field, BindingFlags.Public | BindingFlags.Instance)!.FieldType;
}
