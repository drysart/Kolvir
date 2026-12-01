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
        string MonitorId = "",
        int EdidBytes = 0,
        int Extensions = 0,
        string AbsenceReason = "")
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
        string absence = extensions == 0
            ? "the base block declares no extensions at all, so there is nowhere for an HDR block to live"
            : "";

        for (var block = 1; block <= extensions; block++)
        {
            int offset = block * 128;

            if (offset + 128 > edid.Length)
            {
                // Windows frequently stores only the 128-byte base block. Saying "no HDR block" in that case would
                // read as the monitor making no HDR claim, which is not what the data says - it says the block was
                // never handed over.
                absence = $"Windows stored only {edid.Length} bytes of EDID though it declares {extensions} "
                    + $"extension block(s), so extension {block} - which is where a CTA-861 HDR block would be - is "
                    + "not in the registry";
                break;
            }

            if (edid[offset] != 0x02)
            {
                absence = $"extension {block} is not a CTA-861 block (tag 0x{edid[offset]:X2})";
                continue;
            }

            // CTA-861: byte 2 is where the detailed timing descriptors begin, which is also where the data-block
            // collection ends. Using 127 as the end instead walks into the descriptors and can mistake one for a
            // data block, so the spec's own boundary is used.
            int data = edid[offset + 2];

            if (data is < 4 or > 127)
            {
                absence = $"the CTA-861 extension declares no data blocks (byte 2 = {data})";
                continue;
            }

            int cursor = offset + 4;
            int end = offset + data;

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
                            MonitorId: $"{pnpId}{product:X4}",
                            EdidBytes: edid.Length,
                            Extensions: extensions);
                    }
                }

                cursor += length + 1;
            }

            absence = $"extension {block} is a CTA-861 block with {data - 4} bytes of data blocks but no HDR Static "
                + "Metadata Data Block (extended tag 0x06)";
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
            MinLuminanceCode: 0,
            EdidBytes: edid.Length,
            Extensions: extensions,
            AbsenceReason: absence);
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
    /// <summary>
    /// Parses two synthetic EDIDs — one with a CTA-861 extension carrying an HDR block, one truncated to the base
    /// block — so the block walker is proved on a machine with no HDR monitor to prove it against, and so the
    /// difference between "the monitor declares nothing" and "Windows stored nothing" is demonstrated rather than
    /// claimed.
    /// </summary>
    internal static void SelfCheck(StringBuilder log)
    {
        string withBlock = Describe(Parse(Synthetic(withHdrBlock: true, bytes: 256), "synthetic")!);
        string truncated = Describe(Parse(Synthetic(withHdrBlock: true, bytes: 128), "synthetic")!);
        log.AppendLine($"- **Parser self-check** (synthetic EDIDs, since no HDR display is attached to this "
            + $"machine): a 256-byte EDID with a CTA-861 HDR block parses as **{withBlock}**; the same EDID "
            + $"truncated to 128 bytes parses as **{truncated}**.");
        log.AppendLine();

        static string Describe(Monitor monitor) => monitor.HasHdrBlock
            ? $"{monitor.MaxLuminanceNits:F0} nits max, {monitor.MaxFrameAverageNits:F0} nits frame average, "
                + $"extensions {monitor.Extensions}"
            : $"no block - {monitor.AbsenceReason}";
    }

    /// <summary>A minimal but structurally valid EDID: base block, one CTA-861 extension, one HDR block.</summary>
    private static byte[] Synthetic(bool withHdrBlock, int bytes)
    {
        var edid = new byte[Math.Max(bytes, 128)];

        edid[0] = 0x00;
        edid[1] = 0xFF;
        edid[2] = 0xFF;
        edid[3] = 0xFF;
        edid[4] = 0xFF;
        edid[5] = 0xFF;
        edid[6] = 0xFF;
        edid[7] = 0x00;

        // "SPK" packed five bits per letter, so the parser's decode has something real to decode.
        int packed = (10 << 10) | (16 << 5) | 11;
        edid[8] = (byte)(packed >> 8);
        edid[9] = (byte)packed;
        edid[10] = 0x34;
        edid[11] = 0x12;
        edid[126] = 1;

        // Monitor name descriptor at 54: tag 0xFC.
        edid[54] = 0x00;
        edid[55] = 0x00;
        edid[56] = 0x00;
        edid[57] = 0xFC;
        "SPIKE-SYNTHETIC"u8.CopyTo(edid.AsSpan(59));

        if (edid.Length < 256)
        {
            return edid[..Math.Max(bytes, 128)];
        }

        edid[128] = 0x02;
        edid[129] = 0x03;
        edid[130] = 0x0E;
        edid[131] = 0x00;

        // Extended tag 0x06 with EOTF PQ+HLG, 20 x 50 = 1000 nits, 8 x 50 = 400 nits, min code 0.
        edid[132] = (byte)((7 << 5) | 6);
        edid[133] = 0x06;
        edid[134] = (byte)(withHdrBlock ? 0x03 : 0x00);
        edid[135] = 20;
        edid[136] = 8;
        edid[137] = 0;
        edid[138] = 0x00;

        return edid[..bytes];
    }

    internal static void Report(IReadOnlyList<Monitor> monitors, StringBuilder log)
    {
        SelfCheck(log);

        if (monitors.Count == 0)
        {
            log.AppendLine("- **EDID fallback: no EDID could be read from the registry either**, so no advertised "
                + "luminance is available from the display at all and the ladder is the only instrument.");
            log.AppendLine();
            return;
        }

        log.AppendLine("| EDID (from the registry) | Model | Bytes | Extensions | Max luminance | Max frame average | Min luminance | EOTF |");
        log.AppendLine("|---|---|---|---|---|---|---|---|");

        foreach (var monitor in monitors)
        {
            log.AppendLine(monitor.HasHdrBlock
                ? $"| `{monitor.PnpId}` | {monitor.ModelName} | {monitor.EdidBytes} | {monitor.Extensions} | "
                    + $"**{monitor.MaxLuminanceNits:F0} nits** ({monitor.MaxLuminanceCode} x 50) | "
                    + $"{monitor.MaxFrameAverageNits:F0} nits ({monitor.MaxFrameAverageCode} x 50) | "
                    + $"{monitor.MinLuminanceNits:F4} nits ({monitor.MinLuminanceCode}) | "
                    + $"{(monitor.SupportsPq ? "PQ" : "-")}{(monitor.SupportsHlg ? "+HLG" : string.Empty)} |"
                : $"| `{monitor.PnpId}` | {monitor.ModelName} | {monitor.EdidBytes} | {monitor.Extensions} | "
                    + "not found | - | - | - |");
        }

        log.AppendLine();

        var absent = monitors.Where(monitor => !monitor.HasHdrBlock && monitor.AbsenceReason.Length > 0).ToList();

        if (absent.Count > 0)
        {
            // Absence of the block is a statement about what Windows stored, not about what the monitor claims, and
            // the difference matters: a reader must not conclude an Odyssey does not advertise HDR.
            log.AppendLine("**\"not found\" above is a fact about the registry, not about the panel.** "
                + "The CTA-861 HDR Static Metadata Data Block is what carries a display's advertised peak, and it "
                + "lives in an EDID extension block. Where the block was not found, here is what the stored EDID "
                + "actually said:");

            foreach (var monitor in absent)
            {
                log.AppendLine($"- `{monitor.PnpId}` {monitor.ModelName}: {monitor.AbsenceReason}.");
            }

            log.AppendLine();
            log.AppendLine("So the EDID path is **not yet trustworthy as an advertised-peak source** on those "
                + "monitors, and the figures used for the rail everywhere in this report are `IDXGIOutput6::"
                + "GetDesc1`'s, not these. Nothing above should be read as \"the monitor claims no HDR\": it is "
                + "\"the harness could not get at the block that says\".");
            log.AppendLine();
        }
    }
}
