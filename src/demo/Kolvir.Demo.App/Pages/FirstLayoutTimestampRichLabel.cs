using System.Globalization;
using SkiaSharp;

namespace Kolvir.Demo;

/// <summary>
/// A rich label whose text is stamped with the wall-clock time the first time it is measured or laid
/// out. It exists for the lazy layout page: a label that stays inside a lazy wrapper is never
/// measured or laid out, so its text stays empty until the wrapper becomes effective-in-view.
/// </summary>
internal sealed class FirstLayoutTimestampRichLabel : RichLabel
{
    private bool _stamped;

    /// <summary>Creates an empty label laid out as one fixed-height row.</summary>
    public FirstLayoutTimestampRichLabel()
    {
        AutoSize = false;
        Height = 24f;
        WrapText = false;
        TextAlign = ContentAlignment.MiddleLeft;
        Padding = new Thickness(8f, 0f, 8f, 0f);
        BackColor = Theme.Secondary;
    }

    /// <summary>Whether the timestamp has already been assigned.</summary>
    internal bool HasStamp => _stamped;

    /// <inheritdoc/>
    public override SKSize Measure(SKSize availableSize)
    {
        Stamp();
        return base.Measure(availableSize);
    }

    /// <inheritdoc/>
    protected override void OnLayout()
    {
        Stamp();
        base.OnLayout();
    }

    private void Stamp()
    {
        if (_stamped)
        {
            return;
        }

        _stamped = true;
        Text = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
    }
}
