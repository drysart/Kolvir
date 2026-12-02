using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Kolvir.Backend.Win32.D3D12;

namespace Kolvir.Backend.Win32.Tests;

/// <summary>
/// Every interface identifier and every enumeration constant the Direct3D 12 interop hard-codes,
/// pinned against the Windows SDK's own literal.
/// </summary>
/// <remarks>
/// <para>
/// <b>Three wrong constants reached hardware in one workstream.</b> <c>IID_IDXGIOutput6</c> was written
/// with <c>4b21</c> where the header says <c>4b84</c>, so every <c>QueryInterface</c> for it returned
/// <c>E_NOINTERFACE</c>, no <c>GetDesc1</c> was ever reached, no display reported a luminance, and the
/// PQ rung was dropped on every machine that has one. The frame-latency flag was written as
/// <c>0x100</c> where the header says 64, so the flag was really
/// <c>DXGI_SWAP_CHAIN_FLAG_FULLSCREEN_VIDEO</c>, every chain creation carrying it was refused, and the
/// waitable object the code asks for was never created. The HDR metadata type was written as 0 where
/// the header says 1, so the PQ rung asked the chain to set <em>no</em> metadata. None of the three
/// failed a build, and none of the three failed a test, because there was no test - which is what this
/// file is.
/// </para>
/// <para>
/// <b>The literals are the header's, not the code's.</b> Each assertion names the constant and the
/// header it comes from, and spells the value out again, so a changed digit fails here rather than in
/// somebody's colour output. The values are from Windows SDK 10.0.26100.0:
/// <c>dxgi.h</c>, <c>dxgi1_4.h</c>, <c>dxgi1_5.h</c>, <c>dxgi1_6.h</c>, <c>dxgicommon.h</c>,
/// <c>dxgiformat.h</c>, <c>d3d12.h</c> and <c>winerror.h</c>.
/// </para>
/// </remarks>
[TestClass]
[TestCategory("Platform.Win32")]
public sealed class Win32D3D12ConstantTests
{
    [TestMethod]
    public void EveryInterfaceIdentifierIsTheHeadersOwnLiteral()
    {
        Assert.AreEqual(new Guid("770aae78-f26f-4dba-a829-253c83d1b387"), Factory1Interface, "IID_IDXGIFactory1, dxgi.h");
        Assert.AreEqual(new Guid("645967a4-1392-4310-a798-8053ce3e93fd"), Adapter3Interface, "IID_IDXGIAdapter3, dxgi1_4.h");
        Assert.AreEqual(new Guid("068346e8-aaec-4b84-add7-137f513f77a1"), Output6Interface, "IID_IDXGIOutput6, dxgi1_6.h");
        Assert.AreEqual(new Guid("94d99bdb-f1f8-4ab0-b236-7da0170edab1"), SwapChain3Interface, "IID_IDXGISwapChain3, dxgi.h");
        Assert.AreEqual(new Guid("3d585d5a-bd4a-489e-b1f4-3dbcb6452ffb"), SwapChain4Interface, "IID_IDXGISwapChain4, dxgi1_4.h");
        Assert.AreEqual(new Guid("189819f1-1db6-4b57-be54-1821339b85f7"), DeviceInterface, "IID_ID3D12Device, d3d12.h");
        Assert.AreEqual(new Guid("0ec870a6-5d7e-4c22-8cfc-5baae07616ed"), CommandQueueInterface, "IID_ID3D12CommandQueue, d3d12.h");
        Assert.AreEqual(new Guid("696442be-a72e-4059-bc79-5b5c98040fad"), ResourceInterface, "IID_ID3D12Resource, d3d12.h");
    }

    [TestMethod]
    public void EveryInterfaceIdentifierIsUniqueAndNonEmpty()
    {
        // A copy-paste that leaves two constants naming the same interface is the other way this table
        // goes wrong, and it would pass every per-constant assertion above.
        Guid[] identifiers =
        [
            Factory1Interface,
            Adapter3Interface,
            Output6Interface,
            SwapChain3Interface,
            SwapChain4Interface,
            DeviceInterface,
            CommandQueueInterface,
            ResourceInterface,
        ];

        Assert.AreEqual(identifiers.Length, identifiers.Distinct().Count(), "no two interfaces share an identifier");
        Assert.IsFalse(identifiers.Contains(Guid.Empty), "no interface identifier is the empty GUID");
    }

    [TestMethod]
    public void EveryFormatIsTheHeadersOwnLiteral()
    {
        Assert.AreEqual(87, FormatBgra8Unorm, "DXGI_FORMAT_B8G8R8A8_UNORM, dxgiformat.h");
        Assert.AreEqual(24, FormatRgb10a2Unorm, "DXGI_FORMAT_R10G10B10A2_UNORM, dxgiformat.h");
        Assert.AreEqual(10, FormatRgba16Float, "DXGI_FORMAT_R16G16B16A16_FLOAT, dxgiformat.h");
    }

    [TestMethod]
    public void EveryColorSpaceIsTheHeadersOwnLiteral()
    {
        Assert.AreEqual(0, ColorSpaceRgbFullG22NoneP709, "DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709, dxgicommon.h");
        Assert.AreEqual(1, ColorSpaceRgbFullG10NoneP709, "DXGI_COLOR_SPACE_RGB_FULL_G10_NONE_P709, dxgicommon.h");
        Assert.AreEqual(12, ColorSpaceRgbFullG2084NoneP2020, "DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020, dxgicommon.h");

        // 10 is DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P2020 - the video format an RGB desktop chain
        // refuses by construction, and the question the spike mistook for the scRGB one.
        Assert.AreNotEqual(10, ColorSpaceRgbFullG10NoneP709, "scRGB is not the YCbCr colour space the spike asked about");
    }

    [TestMethod]
    public void EverySwapChainConstantIsTheHeadersOwnLiteral()
    {
        Assert.AreEqual<uint>(0x1u, SwapChainColorSpaceSupportPresent, "DXGI_SWAP_CHAIN_COLOR_SPACE_SUPPORT_FLAG_PRESENT, dxgi1_4.h");
        Assert.AreEqual<uint>(0x20u, UsageRenderTargetOutput, "DXGI_USAGE_RENDER_TARGET_OUTPUT, dxgi.h");
        Assert.AreEqual(1, ScalingNone, "DXGI_SCALING_NONE, dxgi1_2.h");
        Assert.AreEqual<uint>(64u, SwapChainFlagFrameLatencyWaitable, "DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT, dxgi.h");
        Assert.AreEqual(4, SwapEffectFlipDiscard, "DXGI_SWAP_EFFECT_FLIP_DISCARD, dxgi.h");
        Assert.AreEqual(3, SwapEffectFlipSequential, "DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL, dxgi.h");
        Assert.AreEqual(3, AlphaModeIgnore, "DXGI_ALPHA_MODE_IGNORE, dxgi1_2.h");

        // 0x100 is FULLSCREEN_VIDEO, which a windowed flip chain is not; the flag is 64.
        Assert.AreNotEqual<uint>(0x100u, SwapChainFlagFrameLatencyWaitable, "the waitable flag is not the fullscreen-video flag");
    }

    [TestMethod]
    public void EveryDirect3DConstantIsTheHeadersOwnLiteral()
    {
        Assert.AreEqual(0, CommandListTypeDirect, "D3D12_COMMAND_LIST_TYPE_DIRECT, d3d12.h");
        Assert.AreEqual(0, CommandQueueFlagNone, "D3D12_COMMAND_QUEUE_FLAG_NONE, d3d12.h");
        Assert.AreEqual(0, ResourceStatePresent, "D3D12_RESOURCE_STATE_PRESENT, d3d12.h");
        Assert.AreEqual(1, HdrMetadataTypeHdr10, "DXGI_HDR_METADATA_TYPE_HDR10, dxgi1_5.h");
        Assert.AreEqual<uint>(2u, AdapterFlagSoftware, "DXGI_ADAPTER_FLAG_SOFTWARE, dxgi.h");

        // 0 is DXGI_HDR_METADATA_TYPE_NONE, which asks the chain to set no metadata at all.
        Assert.AreNotEqual(0, HdrMetadataTypeHdr10, "HDR10 metadata is type 1, not the none type");
    }

    [TestMethod]
    public void EveryResultCodeIsTheHeadersOwnLiteral()
    {
        Assert.AreEqual(unchecked((int)0x887A0005), ErrorDeviceRemoved, "DXGI_ERROR_DEVICE_REMOVED, winerror.h");
        Assert.AreEqual(unchecked((int)0x887A0007), ErrorDeviceReset, "DXGI_ERROR_DEVICE_RESET, winerror.h");
        Assert.AreEqual(0x087A0001, StatusOccluded, "DXGI_STATUS_OCCLUDED, winerror.h");
    }
}
