namespace Kolvir.Feature.AssetLoading.File;

/// <summary>Settings for the local file asset transport.</summary>
public sealed class FileAssetTransportOptions
{
    /// <summary>
    /// The directory relative <c>file:</c> paths resolve against, or null for the usual relative-path
    /// resolution. When null, a relative path resolves against the current directory first and falls
    /// back to the application base directory when it does not exist in the current directory.
    /// </summary>
    public string? BaseDirectory { get; set; }
}
