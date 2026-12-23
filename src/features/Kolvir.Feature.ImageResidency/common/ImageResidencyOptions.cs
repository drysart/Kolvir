namespace Kolvir.Feature.ImageResidency;

/// <summary>
/// The process-wide budgets the residency manager enforces over managed <see cref="Image"/>
/// controls.
/// </summary>
/// <remarks>
/// A non-positive budget disables that budget. The defaults are deliberately generous: the point of
/// the options is to let an application choose a ceiling, not to surprise one that registers the
/// feature with defaults.
/// </remarks>
public sealed class ImageResidencyOptions
{
    /// <summary>
    /// The most bytes of decoded pixels the manager's managed images may hold in total. Defaults to
    /// 128 MiB; zero or negative disables the decoded budget.
    /// </summary>
    public long MaxDecodedBytes { get; set; } = 128L * 1024 * 1024;

    /// <summary>
    /// The most bytes of retained encoded data the manager's managed images may hold in total.
    /// Defaults to 64 MiB; zero or negative disables the encoded budget.
    /// </summary>
    public long MaxEncodedBytes { get; set; } = 64L * 1024 * 1024;
}
