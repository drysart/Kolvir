namespace Kolvir.Backend.Win32;

/// <summary>
/// The present path a window starts on, set once before any window exists.
/// </summary>
/// <remarks>
/// <para>
/// A window's preference is a property of the window, and an application sets it on the window it gets
/// back. A command-line switch has to act before the window exists, which is the one gap this fills: the
/// window backend seeds its own field from here when it is built.
/// </para>
/// <para>
/// The default is <see cref="HdrPreference.SdrOnly"/>, so a process that says nothing presents exactly as
/// it did before this existed.
/// </para>
/// </remarks>
public static class Win32HdrStartup
{
    /// <summary>What a window built from now on starts with.</summary>
    public static HdrPreference Preference { get; private set; } = HdrPreference.SdrOnly;

    /// <summary>Sets the startup preference. Call it before the first window is created.</summary>
    /// <param name="preference">What windows should start on.</param>
    public static void Apply(HdrPreference preference) => Preference = preference;

    /// <summary>
    /// Reads <c>--hdr auto</c>, <c>--hdr sdr</c> or <c>KOLVIR_HDR=auto</c>.
    /// </summary>
    /// <param name="args">The process arguments.</param>
    /// <returns>What the switches ask for; <see cref="HdrPreference.SdrOnly"/> when they say nothing.</returns>
    /// <remarks>
    /// An unrecognised value is the default rather than an error: a launcher that misspells a switch
    /// should get the safe path, and a window that refuses to open is a worse failure than one that opens
    /// in SDR.
    /// </remarks>
    public static HdrPreference Parse(IReadOnlyList<string>? args)
    {
        if (args is not null)
        {
            for (int index = 0; index < args.Count - 1; index++)
            {
                if (string.Equals(args[index], "--hdr", StringComparison.OrdinalIgnoreCase))
                {
                    return Named(args[index + 1]);
                }
            }
        }

        return Named(Environment.GetEnvironmentVariable("KOLVIR_HDR"));
    }

    private static HdrPreference Named(string? value) =>
        value is not null && (value.Equals("auto", StringComparison.OrdinalIgnoreCase) || value.Equals("hdr", StringComparison.OrdinalIgnoreCase))
            ? HdrPreference.Auto
            : HdrPreference.SdrOnly;
}
