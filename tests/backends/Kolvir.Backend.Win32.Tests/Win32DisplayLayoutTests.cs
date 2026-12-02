using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// The byte layout of every interop structure the display capability query reads or has filled.
/// </summary>
/// <remarks>
/// <para>
/// Offsets and field types, not just sizes. <c>DXGI_ADAPTER_DESC1</c> is the cautionary tale: it was
/// 312 bytes with a <c>LUID</c> half declared eight bytes wide, so every field after it was four bytes
/// late while the size assertion kept passing. A wrong size is rare; a wrong offset is silent.
/// </para>
/// <para>
/// These structures are fed straight to COM and to <c>QueryDisplayConfig</c>, which write through the
/// pointers, so a field that is four bytes short is not a cosmetic error - it is memory the API writes
/// past the end of the buffer.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32DisplayLayoutTests
{
    [TestMethod]
    public void AnOutputDescription1PutsEveryFieldWhereDxgiWritesIt()
    {
        // DXGI_OUTPUT_DESC1: the header (WCHAR[32], RECT, BOOL, enum, HMONITOR) is 96 bytes, then the
        // colour fields and the three luminances fill the remaining 56.
        Assert.AreEqual(152, Marshal.SizeOf<D3D12.DxgiOutputDesc1>(), "DXGI_OUTPUT_DESC1 is 152 bytes on x64");

        Assert.AreEqual(0, OffsetOf<D3D12.DxgiOutputDesc1>("DeviceName"));
        Assert.AreEqual(64, OffsetOf<D3D12.DxgiOutputDesc1>("DesktopCoordinates"));
        Assert.AreEqual(80, OffsetOf<D3D12.DxgiOutputDesc1>("AttachedToDesktop"));
        Assert.AreEqual(84, OffsetOf<D3D12.DxgiOutputDesc1>("Rotation"));
        Assert.AreEqual(88, OffsetOf<D3D12.DxgiOutputDesc1>("Monitor"));
        Assert.AreEqual(96, OffsetOf<D3D12.DxgiOutputDesc1>("BitsPerColor"));
        Assert.AreEqual(100, OffsetOf<D3D12.DxgiOutputDesc1>("ColorSpace"));
        Assert.AreEqual(104, OffsetOf<D3D12.DxgiOutputDesc1>("RedPrimary"));
        Assert.AreEqual(112, OffsetOf<D3D12.DxgiOutputDesc1>("GreenPrimary"));
        Assert.AreEqual(120, OffsetOf<D3D12.DxgiOutputDesc1>("BluePrimary"));
        Assert.AreEqual(128, OffsetOf<D3D12.DxgiOutputDesc1>("WhitePoint"));
        Assert.AreEqual(136, OffsetOf<D3D12.DxgiOutputDesc1>("MinLuminance"));
        Assert.AreEqual(140, OffsetOf<D3D12.DxgiOutputDesc1>("MaxLuminance"));
        Assert.AreEqual(144, OffsetOf<D3D12.DxgiOutputDesc1>("MaxFullFrameLuminance"));
    }

    [TestMethod]
    public void AnOutputDescription1DeclaresTheHeaderTypesTheSdkDoes()
    {
        Assert.AreEqual(typeof(D3D12.RECT), FieldType<D3D12.DxgiOutputDesc1>("DesktopCoordinates"));
        Assert.AreEqual(typeof(int), FieldType<D3D12.DxgiOutputDesc1>("AttachedToDesktop"), "BOOL is four bytes");
        Assert.AreEqual(typeof(int), FieldType<D3D12.DxgiOutputDesc1>("Rotation"));
        Assert.AreEqual(typeof(IntPtr), FieldType<D3D12.DxgiOutputDesc1>("Monitor"), "HMONITOR is pointer-sized");
        Assert.AreEqual(typeof(uint), FieldType<D3D12.DxgiOutputDesc1>("BitsPerColor"));
        Assert.AreEqual(typeof(int), FieldType<D3D12.DxgiOutputDesc1>("ColorSpace"), "a four-byte DXGI_COLOR_SPACE_TYPE");
        Assert.AreEqual(typeof(float), FieldType<D3D12.DxgiOutputDesc1>("MinLuminance"));
        Assert.AreEqual(typeof(float), FieldType<D3D12.DxgiOutputDesc1>("MaxLuminance"));
        Assert.AreEqual(typeof(float), FieldType<D3D12.DxgiOutputDesc1>("MaxFullFrameLuminance"));

        // WCHAR[32] is 64 bytes because C#'s char is two bytes: the width the DeviceName offset proves.
        Assert.AreEqual(typeof(char), FixedElementType<D3D12.DxgiOutputDesc1>("DeviceName"));
        Assert.AreEqual(64, OffsetOf<D3D12.DxgiOutputDesc1>("DesktopCoordinates")
            - OffsetOf<D3D12.DxgiOutputDesc1>("DeviceName"));
        CollectionAssert.AreEqual(
            new[] { typeof(float), typeof(float) },
            FixedElements<D3D12.DxgiOutputDesc1>("RedPrimary"));
        Assert.AreEqual(8, OffsetOf<D3D12.DxgiOutputDesc1>("GreenPrimary")
            - OffsetOf<D3D12.DxgiOutputDesc1>("RedPrimary"));
    }

    [TestMethod]
    public void ADeviceInfoHeaderPutsTheLuidAndSizeWhereTheApiReadsThem()
    {
        Assert.AreEqual(20, Marshal.SizeOf<DisplayConfig.DeviceInfoHeader>());
        Assert.AreEqual(0, OffsetOf<DisplayConfig.DeviceInfoHeader>("Type"));
        Assert.AreEqual(4, OffsetOf<DisplayConfig.DeviceInfoHeader>("Size"));
        Assert.AreEqual(8, OffsetOf<DisplayConfig.DeviceInfoHeader>("AdapterId"));
        Assert.AreEqual(16, OffsetOf<DisplayConfig.DeviceInfoHeader>("Id"));

        Assert.AreEqual(typeof(uint), FieldType<DisplayConfig.DeviceInfoHeader>("Type"));
        Assert.AreEqual(typeof(uint), FieldType<DisplayConfig.DeviceInfoHeader>("Size"));
        Assert.AreEqual(typeof(DisplayConfig.Luid), FieldType<DisplayConfig.DeviceInfoHeader>("AdapterId"));
        Assert.AreEqual(typeof(uint), FieldType<DisplayConfig.DeviceInfoHeader>("Id"));
    }

    [TestMethod]
    public void ALuidIsTwoFourByteHalves()
    {
        Assert.AreEqual(8, Marshal.SizeOf<DisplayConfig.Luid>());
        Assert.AreEqual(0, OffsetOf<DisplayConfig.Luid>("LowPart"));
        Assert.AreEqual(4, OffsetOf<DisplayConfig.Luid>("HighPart"));
        Assert.AreEqual(typeof(uint), FieldType<DisplayConfig.Luid>("LowPart"), "LUID.LowPart is a DWORD");
        Assert.AreEqual(typeof(int), FieldType<DisplayConfig.Luid>("HighPart"), "LUID.HighPart is a signed LONG");
    }

    [TestMethod]
    public void APathPutsTheSourceTargetAndFlagsWhereQueryDisplayConfigWritesThem()
    {
        Assert.AreEqual(20, Marshal.SizeOf<DisplayConfig.PathSourceInfo>());
        Assert.AreEqual(0, OffsetOf<DisplayConfig.PathSourceInfo>("AdapterId"));
        Assert.AreEqual(8, OffsetOf<DisplayConfig.PathSourceInfo>("Id"));
        Assert.AreEqual(12, OffsetOf<DisplayConfig.PathSourceInfo>("ModeInfoIdx"));
        Assert.AreEqual(16, OffsetOf<DisplayConfig.PathSourceInfo>("StatusFlags"));

        Assert.AreEqual(48, Marshal.SizeOf<DisplayConfig.PathTargetInfo>());
        Assert.AreEqual(0, OffsetOf<DisplayConfig.PathTargetInfo>("AdapterId"));
        Assert.AreEqual(8, OffsetOf<DisplayConfig.PathTargetInfo>("Id"));
        Assert.AreEqual(12, OffsetOf<DisplayConfig.PathTargetInfo>("ModeInfoIdx"));
        Assert.AreEqual(16, OffsetOf<DisplayConfig.PathTargetInfo>("OutputTechnology"));
        Assert.AreEqual(20, OffsetOf<DisplayConfig.PathTargetInfo>("Rotation"));
        Assert.AreEqual(24, OffsetOf<DisplayConfig.PathTargetInfo>("Scaling"));
        Assert.AreEqual(28, OffsetOf<DisplayConfig.PathTargetInfo>("RefreshRate"));
        Assert.AreEqual(36, OffsetOf<DisplayConfig.PathTargetInfo>("ScanLineOrdering"));
        Assert.AreEqual(40, OffsetOf<DisplayConfig.PathTargetInfo>("TargetAvailable"));
        Assert.AreEqual(44, OffsetOf<DisplayConfig.PathTargetInfo>("StatusFlags"));

        Assert.AreEqual(72, Marshal.SizeOf<DisplayConfig.PathInfo>());
        Assert.AreEqual(0, OffsetOf<DisplayConfig.PathInfo>("SourceInfo"));
        Assert.AreEqual(20, OffsetOf<DisplayConfig.PathInfo>("TargetInfo"));
        Assert.AreEqual(68, OffsetOf<DisplayConfig.PathInfo>("Flags"));
        Assert.AreEqual(typeof(DisplayConfig.Rational), FieldType<DisplayConfig.PathTargetInfo>("RefreshRate"));
    }

    [TestMethod]
    public void AModeInfoIsSixtyFourBytesBecauseItsLargestUnionMemberIsFortyEight()
    {
        // QueryDisplayConfig writes an array of these. A short structure does not fail the call; the
        // API writes past the end of the element.
        Assert.AreEqual(8, Marshal.SizeOf<DisplayConfig.Rational>());
        Assert.AreEqual(8, Marshal.SizeOf<DisplayConfig.TwoDimensionalRegion>());

        Assert.AreEqual(48, Marshal.SizeOf<DisplayConfig.VideoSignalInfo>());
        Assert.AreEqual(0, OffsetOf<DisplayConfig.VideoSignalInfo>("PixelRate"));
        Assert.AreEqual(8, OffsetOf<DisplayConfig.VideoSignalInfo>("HSyncFreq"));
        Assert.AreEqual(16, OffsetOf<DisplayConfig.VideoSignalInfo>("VSyncFreq"));
        Assert.AreEqual(24, OffsetOf<DisplayConfig.VideoSignalInfo>("ActiveSize"));
        Assert.AreEqual(32, OffsetOf<DisplayConfig.VideoSignalInfo>("TotalSize"));
        Assert.AreEqual(40, OffsetOf<DisplayConfig.VideoSignalInfo>("VideoStandard"));
        Assert.AreEqual(44, OffsetOf<DisplayConfig.VideoSignalInfo>("ScanLineOrdering"));

        Assert.AreEqual(48, Marshal.SizeOf<DisplayConfig.TargetMode>());
        Assert.AreEqual(64, Marshal.SizeOf<DisplayConfig.ModeInfo>());
        Assert.AreEqual(0, OffsetOf<DisplayConfig.ModeInfo>("InfoType"));
        Assert.AreEqual(4, OffsetOf<DisplayConfig.ModeInfo>("Id"));
        Assert.AreEqual(8, OffsetOf<DisplayConfig.ModeInfo>("AdapterId"));
        Assert.AreEqual(16, OffsetOf<DisplayConfig.ModeInfo>("TargetMode"));
        Assert.AreEqual(typeof(DisplayConfig.TargetMode), FieldType<DisplayConfig.ModeInfo>("TargetMode"));
    }

    [TestMethod]
    public void ASourceDeviceNameHoldsThirtyTwoWideCharactersAfterItsHeader()
    {
        Assert.AreEqual(84, Marshal.SizeOf<DisplayConfig.SourceDeviceName>());
        Assert.AreEqual(0, OffsetOf<DisplayConfig.SourceDeviceName>("Header"));
        Assert.AreEqual(20, OffsetOf<DisplayConfig.SourceDeviceName>("ViewGdiDeviceName"));
        Assert.AreEqual(typeof(DisplayConfig.DeviceInfoHeader), FieldType<DisplayConfig.SourceDeviceName>("Header"));
        Assert.AreEqual(typeof(char), FixedElementType<DisplayConfig.SourceDeviceName>("ViewGdiDeviceName"));
        Assert.AreEqual(64, Marshal.SizeOf<DisplayConfig.SourceDeviceName>()
            - OffsetOf<DisplayConfig.SourceDeviceName>("ViewGdiDeviceName"));
    }

    [TestMethod]
    public void ASdrWhiteLevelRequestIsAHeaderAndOneUnsignedLong()
    {
        Assert.AreEqual(24, Marshal.SizeOf<DisplayConfig.SdrWhiteLevelInfo>());
        Assert.AreEqual(0, OffsetOf<DisplayConfig.SdrWhiteLevelInfo>("Header"));
        Assert.AreEqual(20, OffsetOf<DisplayConfig.SdrWhiteLevelInfo>("SdrWhiteLevel"));
        Assert.AreEqual(typeof(DisplayConfig.DeviceInfoHeader), FieldType<DisplayConfig.SdrWhiteLevelInfo>("Header"));
        Assert.AreEqual(typeof(uint), FieldType<DisplayConfig.SdrWhiteLevelInfo>("SdrWhiteLevel"));
    }

    private static int OffsetOf<T>(string field) =>
        (int)Marshal.OffsetOf(typeof(T), field)!;

    private static Type FieldType<T>(string field) =>
        typeof(T).GetField(field, BindingFlags.Public | BindingFlags.Instance)!.FieldType;

    private static Type FixedElementType<T>(string field) =>
        FixedBuffer<T>(field).ElementType;

    private static Type[] FixedElements<T>(string field) =>
        Enumerable.Repeat(FixedBuffer<T>(field).ElementType, FixedBuffer<T>(field).Length).ToArray();

    private static FixedBufferAttribute FixedBuffer<T>(string field) =>
        typeof(T).GetField(field, BindingFlags.Public | BindingFlags.Instance)!
            .GetCustomAttribute<FixedBufferAttribute>()
        ?? throw new AssertFailedException($"{typeof(T).Name}.{field} is not a fixed buffer.");
}
