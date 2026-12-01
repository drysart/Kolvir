using System.Globalization;
using System.Text;
using Microsoft.Win32;

namespace Kolvir.Spike.Hdr;

/// <summary>
/// Reads the monitors' EDID from the registry and pulls the CTA-861 HDR Static Metadata Data Block out of it,
/// which is the panel's own advertised peak luminance — available even when DXGI will not answer.
/// </summary>
/// <remarks>
/// <para>
/// Two reasons this exists. The first is that <c>IDXGIAdapter1::EnumOutputs</c> can legitimately return
/// <c>DXGI_ERROR_NOT_FOUND</c> — on a machine with no display adapter, and apparently on at least one desktop
/// that has one — and a harness that then reports "the panel could not be asked" has learned nothing. The
/// second is that the EDID figure is what the *display* advertises, so it is the right thing to print beside
/// whatever DXGI says: if the two disagree, that disagreement is the finding.
/// </para>
/// <para>
/// The numbers are CTA-861-G's, and the units are not obvious: <c>desired_content_max_luminance</c> and
/// <c>desired_content_max_frame_avg_luminance</c> are codes in units of **50 nits**, while
/// <c>desired_content_min_luminance</c> is a code where the luminance is
/// <c>maxLuminance x (code / 255)^2</c>. Both are computed here rather than reported raw, and the raw code is
/// printed beside them.
/// </para>
/// </remarks>
internal static class EdidProbe
{
    /// <summary>One display's advertised HDR metadata, as the display itself declares it.</summary>
    internal sealed record Monitor(
        string RegistryKey,
        string ModelName,
        string PnpId,
        bool HasHdrBlock,
        int EotfFlags,
        int MaxLuminanceCode,
        int MaxFrameAverageCode,
        int MinLuminanceCode,
        string MonitorId = "")
    {
        /// <summary><c>desired_content_max_luminance</c> in nits, or 0 when the block is missing.</summary>
        internal double MaxLuminanceNits => HasHdrBlock ? MaxLuminanceCode * 50.0 : 0;

        /// <summary><c>desired_content_max_frame_avg_luminance</c> in nits, or 0 when the block is missing.</summary>
        internal double MaxFrameAverageNits => HasHdrBlock ? MaxFrameAverageCode * 50.0 : 0;

        /// <summary><c>desired_content_min_luminance</c> in nits, or 0 when the block is missing.</summary>
        internal double MinLuminanceNits =>
            HasHdrBlock && MaxLuminanceNits > 0 ? MaxLuminanceNits * Math.Pow(MinLuminanceCode / 255.0, 2) : 0;

        /// <summary>True when the EOTF flags offer PQ (ST 2084), bit 1 of the first byte.</summary>
        internal bool SupportsPq => (EotfFlags & 0x02) != 0;

        /// <summary>True when the EOTF flags offer HLG, bit 2.</summary>
        internal bool SupportsHlg => (EotfFlags & 0x04) != 0;
    }

    internal static IReadOnlyList<Monitor> ReadAll(StringBuilder log)
    {
        var monitors = new List<Monitor>();

        try
        {
            using var display = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\DISPLAY");

            if (display is null)
            {
                return monitors;
            }

            foreach (string vendor in display.GetSubKeyNames())
            {
                using var vendorKey = display.OpenSubKey(vendor);

                if (vendorKey is null)
                {
                    continue;
                }

                foreach (string instance in vendorKey.GetSubKeyNames())
                {
                    string path = $@"{vendorKey.Name}\{instance}\Device Parameters";
                    byte[]? edid;

                    try
                    {
                        using var parameters = Registry.LocalMachine.OpenSubKey(
                            $@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{vendor}\{instance}\Device Parameters");

                        edid = parameters?.GetValue("EDID") as byte[];
                    }
                    catch
                    {
                        continue;
                    }

                    if (edid is null || edid.Length < 128 || !LooksLikeEdid(edid))
                    {
                        continue;
                    }

                    var monitor = Parse(edid, path);

                    if (monitor is not null)
                    {
                        monitors.Add(monitor);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            log.AppendLine($"- The EDID fallback could not read the registry: `{exception.GetType().Name}: {exception.Message}`");
            log.AppendLine();
        }

        return monitors;
    }

    private static bool LooksLikeEdid(byte[] edid)
    {
        byte[] header = [0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00];

        for (var index = 0; index < header.Length; index++)
        {
            if (edid[index] != header[index])
            {
                return false;
            }
        }

        return true;
    }

    private static Monitor? Parse(byte[] edid, string path)
    {
        // Base block: manufacturer id in the first two bytes after the header, packed 5 bits per letter.
        int packed = (edid[8] << 8) | edid[9];
        char first = (char)('A' + ((packed >> 10) & 0x1F) - 1);
        char second = (char)('A' + ((packed >> 5) & 0x1F) - 1);
        char third = (char)('A' + (packed & 0x1F) - 1);
        string pnpId = $"{first}{second}{third}";

        ushort product = (ushort)(edid[11] << 8 | edid[10]);
        string model = ReadModelName(edid);

        int extensions = edid[126];

        for (var block = 1; block <= extensions; block++)
        {
            int offset = block * 128;

            if (offset + 128 > edid.Length || edid[offset] != 0x02)
            {
                continue;
            }

            // CTA-861: byte 2 is the offset of the first data block inside the extension; a zero means no
            // data blocks, and 0x04 is the start of the data block collection's minimum for newer revisions.
            int data = edid[offset + 2];

            if (data == 0)
            {
                continue;
            }

            int cursor = offset + data;
            int end = offset + 127;

            while (cursor < end)
            {
                int header = edid[cursor];

                if (header == 0)
                {
                    break;
                }

                int tag = header >> 5;
                int length = header & 0x1F;

                if (tag == 7 && length > 0 && cursor + 1 < edid.Length && edid[cursor + 1] == 0x06)
                {
                    int payload = cursor + 2;
                    int available = Math.Min(length - 1, (end - payload));

                    if (available >= 1)
                    {
                        int eotf = edid[payload];
                        int maxCode = available >= 2 ? edid[payload + 1] : 0;
                        int frameAverageCode = available >= 3 ? edid[payload + 2] : 0;
                        int minCode = available >= 4 ? edid[payload + 3] : 0;

                        return new Monitor(
                            path,
                            model.Length > 0 ? model : $"product 0x{product:X4}",
                            pnpId,
                            HasHdrBlock: true,
                            EotfFlags: eotf,
                            MaxLuminanceCode: maxCode,
                            MaxFrameAverageCode: frameAverageCode,
                            MinLuminanceCode: minCode,
                            MonitorId: $"{pnpId}{product:X4}");
                    }
                }

                cursor += length + 1;
            }

            // No HDR block in this extension; keep looking in the others and report absence at the end.
        }

        return new Monitor(
            path,
            model.Length > 0 ? model : $"product 0x{product:X4}",
            pnpId,
            HasHdrBlock: false,
            EotfFlags: 0,
            MonitorId: $"{pnpId}{product:X4}",
            MaxLuminanceCode: 0,
            MaxFrameAverageCode: 0,
            MinLuminanceCode: 0);
    }

    /// <summary>The monitor name descriptor (tag 0xFC) from the base block, which is what the OSD and the vendor call it.</summary>
    private static string ReadModelName(byte[] edid)
    {
        int[] descriptors = [54, 72, 90, 108];

        foreach (int offset in descriptors)
        {
            if (offset + 18 > 128 || edid[offset] != 0x00 || edid[offset + 1] != 0x00)
            {
                continue;
            }

            if (edid[offset + 3] != 0xFC)
            {
                continue;
            }

            var text = new StringBuilder();

            for (var index = 5; index < 18; index++)
            {
                byte value = edid[offset + index];

                if (value == 0x0A || value == 0x00)
                {
                    break;
                }

                text.Append((char)value);
            }

            return text.ToString().Trim();
        }

        return string.Empty;
    }

    /// <summary>Prints every monitor's EDID HDR block, so the table can be read rather than summarised.</summary>
    internal static void Report(IReadOnlyList<Monitor> monitors, StringBuilder log)
    {
        if (monitors.Count == 0)
        {
            log.AppendLine("- **EDID fallback: no EDID could be read from the registry either**, so no advertised "
                + "luminance is available from the display at all and the ladder is the only instrument.");
            log.AppendLine();
            return;
        }

        log.AppendLine("| EDID (from the registry) | Model | Max luminance | Max frame average | Min luminance | EOTF |");
        log.AppendLine("|---|---|---|---|---|---|");

        foreach (var monitor in monitors)
        {
            log.AppendLine(monitor.HasHdrBlock
                ? $"| `{monitor.PnpId}` | {monitor.ModelName} | **{monitor.MaxLuminanceNits:F0} nits** "
                    + $"(`{monitor.MaxLuminanceCode}` x 50) | {monitor.MaxFrameAverageNits:F0} nits "
                    + $"(`{monitor.MaxFrameAverageCode}` x 50) | {monitor.MinLuminanceNits:F4} nits "
                    + $"(`{monitor.MinLuminanceCode}`) | "
                    + $"{(monitor.SupportsPq ? "PQ" : "-")}{(monitor.SupportsHlg ? "+HLG" : string.Empty)} |"
                : $"| `{monitor.PnpId}` | {monitor.ModelName} | no CTA-861 HDR block | - | - | - |");
        }

        log.AppendLine();
    }
}
