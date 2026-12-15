using SkiaSharp;

namespace Kolvir;

/// <summary>
/// The heavyweight half of a font: the typeface that resolved, the <c>SKFont</c> built from it, the
/// metrics read once, and the caches every measurement and paint pass uses.
/// </summary>
/// <remarks>
/// <para>
/// One of these exists per description in use, shared by every <see cref="Font"/> that has that
/// description. That sharing is the point: a control that measures a word against an equal font hits
/// the width cache the first font filled, and a Virtual DOM pass that rebuilds a font per node pays
/// nothing for it.
/// </para>
/// <para>
/// <b>Lifetime is the garbage collector's job.</b> There is no reference count and nothing to
/// dispose: the manager holds this object weakly, the fonts that realized it hold it strongly, and
/// when the last of those goes away the collector collects it. Its finalizer does one thing - remove
/// its own table entry, and only if that entry is still this instance's - and touches no Skia object,
/// because every SkiaSharp object here closes its own handle from its own finalizer.
/// </para>
/// <para>
/// Identity is the point, so this type is not value-equal and is never compared with another
/// realization of the same description. Two of those can exist at once after an invalidation: the
/// fonts that had already realized the old face keep it until they look again.
/// </para>
/// </remarks>
internal sealed class RealizedFont
{
    /// <summary>The printable ASCII a font is expected to cover, checked once when the font is made.</summary>
    private const string AsciiProbe =
        " !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~";

    /// <summary>How many word widths are remembered before the cache starts over.</summary>
    private const int WidthCacheLimit = 8192;

    /// <summary>How many strings remember how they split into faces before that cache starts over.</summary>
    private const int RunCacheLimit = 4096;

    /// <summary>
    /// Shorter strings measure word by word - a "batch" there spends more on the walk that sets it up
    /// than the measuring saves; a longer fragment list is what the threadpool pre-measure runs over.
    /// </summary>
    private const int BatchMinFragmentCount = 8;

    /// <summary>How many code points a font resolves a fallback face for before it stops caching them.</summary>
    private const int FallbackCacheLimit = 512;

    private readonly FontKey _key;
    private readonly SKTypeface? _typeface;
    private readonly SKFont _font;
    private readonly float _lineHeight;
    private readonly float _baselineOffset;
    private readonly float _descent;
    private readonly float _leading;
    private readonly float _capHeight;
    private readonly float _xHeight;
    private readonly bool _fixedFace;

    /// <summary>
    /// The style asked of a fallback face, so a bold field gets the bold face of the family that
    /// covers the character rather than the regular one.
    /// </summary>
    private readonly SKFontStyle _style;

    /// <summary>
    /// Whether the primary face has a glyph for every printable ASCII character, which lets the common
    /// string skip the coverage check entirely.
    /// </summary>
    private readonly bool _coversAscii;

    /// <summary>Guards every cache below: measurement runs on the UI thread and on threadpool threads at once.</summary>
    private readonly object _gate = new();

    private readonly Dictionary<string, float> _widths = new(StringComparer.Ordinal);

    /// <summary>
    /// Strings already split into single-face runs. Drawing asks for this on every frame, so a
    /// string that has been drawn once costs one dictionary lookup afterwards.
    /// </summary>
    private readonly Dictionary<string, TextRun[]> _runs = new(StringComparer.Ordinal);

    /// <summary>Code point to the font that covers it, or null when no installed face does.</summary>
    private readonly Dictionary<int, SKFont?> _coverage = new();

    /// <summary>
    /// Family and style to the font that draws with it at this font's size. Keyed by family rather
    /// than by typeface because the platform hands back a new wrapper for the same face on every
    /// query, and a run is a family, not a wrapper.
    /// </summary>
    private readonly Dictionary<(string Family, int Weight, SKFontStyleSlant Slant), SKFont> _faceFonts = new();

    /// <summary>The fallback faces this font owns, which releasing it hands to the collector.</summary>
    private readonly List<SKTypeface> _ownedFaces = new();

    /// <summary>The manager's entry for this realization, so its finalizer can remove exactly it.</summary>
    private WeakReference<RealizedFont>? _reference;

    /// <summary>Resolves one description and builds the objects the rest of the library measures with.</summary>
    /// <param name="key">The description to realize.</param>
    internal RealizedFont(FontKey key)
    {
        _key = key;

        var (owned, typeface, fixedFace) = ResolveFace(key);
        _typeface = owned;
        _fixedFace = fixedFace;
        _style = new SKFontStyle(
            key.Weight,
            (int)SKFontStyleWidth.Normal,
            key.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);

        _font = new SKFont(typeface, key.Size)
        {
            Subpixel = true,
            Edging = SKFontEdging.Antialias,
        };

        if (fixedFace)
        {
            // Layout metrics are the point of a registered face, so its advances and the font's own
            // ascent/descent are taken unhinted and unrounded. Without this the FreeType backend
            // rounds advances to whole pixels while CoreText and DirectWrite do not, and the same
            // file measures differently on Linux for no reason the caller can see. A font resolved
            // by family name keeps exactly the settings it always had.
            _font.LinearMetrics = true;
            _font.Hinting = SKFontHinting.None;
            _font.BaselineSnap = false;
        }

        var metrics = _font.Metrics;
        _baselineOffset = -metrics.Ascent;
        _lineHeight = -metrics.Ascent + metrics.Descent + metrics.Leading;
        _descent = metrics.Descent;
        _leading = metrics.Leading;

        // Fonts frequently report a zero cap height and an x-height of zero along with it, and a
        // trim to zero would collapse the box, so both fall back to a proportion of the ascent. The
        // chain lives here rather than in each drawing path because RichLabel's decorations and a
        // trimmed text box have to agree about where the letters are.
        _capHeight = CapHeightOf(metrics.CapHeight, -metrics.Ascent);
        _xHeight = XHeightOf(metrics.XHeight, _capHeight);
        _coversAscii = CoversAscii(_font);
    }

    /// <summary>Removes this realization's manager entry when the object is collected.</summary>
    /// <remarks>
    /// The manager verifies that the entry is still this object's own weak reference before removing
    /// it, so a realization that was invalidated while it was alive cannot delete its successor's
    /// entry. Nothing is disposed here; see the type's remarks.
    /// </remarks>
    ~RealizedFont()
    {
        if (_reference is { } reference)
        {
            FontManager.Remove(_key, reference);
        }
    }

    /// <summary>The em size this realization was built at, in logical pixels.</summary>
    internal float Size => _font.Size;

    /// <summary>Distance between two baselines, in logical pixels.</summary>
    internal float LineHeight => _lineHeight;

    /// <summary>Distance from the top of a line box to the baseline.</summary>
    internal float BaselineOffset => _baselineOffset;

    /// <summary>
    /// Distance from the top of a line box to the baseline, named as the metric rather than as the
    /// offset it is used as: the same number as <see cref="BaselineOffset"/>.
    /// </summary>
    internal float Ascent => _baselineOffset;

    /// <summary>Distance from the baseline to the bottom of the line box, below the descenders.</summary>
    internal float Descent => _descent;

    /// <summary>The extra space the font asks for between lines, which is zero for most faces.</summary>
    internal float Leading => _leading;

    /// <summary>
    /// The cap height: where capital letters reach above the baseline, or seven tenths of the ascent
    /// for a face that reports none.
    /// </summary>
    internal float CapHeight => _capHeight;

    /// <summary>
    /// The x-height: where lowercase letters without ascenders reach above the baseline, or seven
    /// tenths of the cap height for a face that reports none.
    /// </summary>
    internal float XHeight => _xHeight;

    /// <summary>
    /// The cap height to use: the reported one, or seven tenths of the ascent when the face reports
    /// none.
    /// </summary>
    /// <param name="reported">The face's own cap height, as its metrics state it.</param>
    /// <param name="ascent">The face's ascent, positive and measured up from the baseline.</param>
    /// <returns>The cap height, in logical pixels.</returns>
    /// <remarks>
    /// <para>
    /// A face is allowed to report no cap height, and the three text backends do not agree about
    /// which ones do: FreeType, DirectWrite and CoreText read the same tables differently, and a face
    /// loaded from a file may fill in none of the optional metrics at all. A zero is not a
    /// measurement, so it is replaced rather than trusted - a trim to zero would collapse a box to
    /// nothing. A negative value is treated the same way, for the same reason.
    /// </para>
    /// <para>
    /// This is a pure function of two numbers rather than a step inside the constructor - and it
    /// takes them rather than <c>SKFontMetrics</c>, which cannot be built by hand - so the fallback
    /// can be tested on metrics that no installed face on a machine reports.
    /// </para>
    /// </remarks>
    internal static float CapHeightOf(float reported, float ascent) =>
        reported > 0f ? reported : ascent * 0.7f;

    /// <summary>
    /// The x-height to use: the reported one, or seven tenths of <paramref name="capHeight"/> when
    /// the face reports none.
    /// </summary>
    /// <param name="reported">The face's own x-height, as its metrics state it.</param>
    /// <param name="capHeight">
    /// The cap height already resolved by <see cref="CapHeightOf"/>, which is what the fallback is a
    /// proportion of - the two fallbacks are one chain, so an x-height is never derived from a zero.
    /// </param>
    /// <returns>The x-height, in logical pixels.</returns>
    internal static float XHeightOf(float reported, float capHeight) =>
        reported > 0f ? reported : capHeight * 0.7f;

    /// <summary>The Skia font that draws the primary face at this size.</summary>
    internal SKFont SkFont => _font;

    /// <summary>Hands the manager's entry for this realization to the object, for its finalizer.</summary>
    /// <param name="reference">The weak reference the manager stored under this realization's key.</param>
    internal void Attach(WeakReference<RealizedFont> reference) => _reference = reference;

    /// <summary>
    /// Resolves a description to a face: the registry first, then the platform's own families.
    /// </summary>
    /// <param name="key">The description to resolve.</param>
    /// <returns>
    /// The typeface to use, the typeface this object owns (null when the face belongs to somebody
    /// else), and whether the face came from the registry, which decides the layout settings.
    /// </returns>
    /// <remarks>
    /// A registered family wins over a system family of the same name. That is a capability rather
    /// than an accident: an application that registers its own "Inter" - or its own "Segoe UI" -
    /// gets that face everywhere, including in the theme, without naming a different family anywhere
    /// in its code.
    /// </remarks>
    private static (SKTypeface? Owned, SKTypeface Typeface, bool Fixed) ResolveFace(FontKey key)
    {
        if (FontRegistry.Current.TryResolve(key.Family, key.Weight, key.Italic, out var face))
        {
            // The registry keeps bytes, so each realization builds its own typeface from them and
            // owns it. That is what lets unregistering drop the registry's copy without pulling a
            // face out from under a font that is still drawing with it.
            using var data = SKData.CreateCopy(face.Data.Span);
            var registered = SKTypeface.FromData(data);
            if (registered is not null && registered != SKTypeface.Empty)
            {
                return (registered, registered, true);
            }

            registered?.Dispose();
        }

        var style = new SKFontStyle(
            key.Weight,
            (int)SKFontStyleWidth.Normal,
            key.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);

        var typeface = SKTypeface.FromFamilyName(key.Family.Length == 0 ? null : key.Family, style);
        if (typeface is null || typeface == SKTypeface.Empty)
        {
            // The default face belongs to SkiaSharp, so it is neither wrapped nor disposed here.
            typeface?.Dispose();
            return (null, SKTypeface.Default, false);
        }

        return (typeface, typeface, false);
    }

    /// <summary>
    /// The family name the platform treats as its default, or null when it reports none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Asked for by <see cref="Font"/>'s constructor when no family is given, and cached: the answer
    /// cannot change while the process runs, and asking is one native call. SkiaSharp ignores the
    /// requested weight and slant when a typeface is asked for by a null family name - DirectWrite
    /// answers the default face whatever style is asked for - so a description that names the default
    /// family is the only way it can express "the default family in bold", and naming it before the
    /// key is built is what lets such a description share a realization with the same family named
    /// explicitly.
    /// </para>
    /// <para>
    /// Null is a real answer - a headless platform, or a font manager with nothing installed - and it
    /// is cached like any other, so a description made without a family stays unnamed on such a
    /// platform rather than re-asking per construction.
    /// </para>
    /// </remarks>
    /// <returns>The platform's default family name, or null.</returns>
    internal static string? DefaultFamilyName() => PlatformDefaultFamily.Value;

    /// <summary>The one native lookup behind <see cref="DefaultFamilyName"/>.</summary>
    private static readonly Lazy<string?> PlatformDefaultFamily = new(ComputeDefaultFamilyName);

    /// <summary>Asks the platform for its default face and reports the family it belongs to.</summary>
    /// <returns>The default family name, or null when the platform reports none.</returns>
    private static string? ComputeDefaultFamilyName()
    {
        var typeface = SKTypeface.FromFamilyName(null, SKFontStyle.Normal);

        if (typeface is null || typeface == SKTypeface.Empty)
        {
            typeface?.Dispose();
            return null;
        }

        try
        {
            string? family = typeface.FamilyName;
            return string.IsNullOrEmpty(family) ? null : family;
        }
        finally
        {
            typeface.Dispose();
        }
    }

    /// <summary>The advance width of <paramref name="text"/> in this font, in logical pixels.</summary>
    /// <param name="text">The text to measure. Must not be null or empty.</param>
    /// <returns>The width the text occupies when drawn at this font's size.</returns>
    internal float MeasureWidth(string text)
    {
        // Laying text out asks for the width of a word, and asks again on every pass: a window that
        // is being resized measures the same words thousands of times, and measuring them is the whole
        // cost of the pass. A word's width cannot change while the text and this font are the same, so
        // it is worth remembering - a resize then spends its time building lines rather than shaping
        // glyphs it has already shaped.
        lock (_gate)
        {
            if (_widths.TryGetValue(text, out float known))
            {
                return known;
            }
        }

        // Measuring stays outside the lock: the native call is the expensive part, and threads that
        // measure different words are exactly the parallel work this exists for.
        float width = MeasureByFace(text);

        lock (_gate)
        {
            // Text that is mostly unique - a log, a chat that never repeats a word - would grow this
            // without bound, and a miss only costs a measurement, so it starts over instead.
            if (_widths.Count >= WidthCacheLimit)
            {
                _widths.Clear();
            }

            _widths[text] = width;
        }

        return width;
    }

    /// <summary>
    /// The widths of a run of fragments at consecutive offsets in <paramref name="text"/>, in fragment
    /// order, so a whole span's worth of words can be measured in a handful of native calls rather
    /// than one per word.
    /// </summary>
    /// <param name="text">The span text the fragments came from splitting.</param>
    /// <param name="starts">The start offset of each fragment within <paramref name="text"/>.</param>
    /// <param name="lengths">The length of each fragment.</param>
    /// <returns>One breadth per fragment, in logical pixels.</returns>
    /// <remarks>
    /// <para>
    /// Measuring fragments one by one is a native call per word, and many short calls made at once
    /// from threadpool threads collapse inside Skia - an order of magnitude slower than the same work
    /// done serially. One call per face-run over the whole span, read back as per-glyph advances, is
    /// a long call each, and long calls are what scale across threads. The two routes agree: a run's
    /// advances are the same whether it is measured as a whole or word by word, so summing each
    /// fragment's glyph advances gives the width that fragment occupies in that run.
    /// </para>
    /// <para>
    /// The batched route is used only when it is provably the same measurement: the advances come
    /// back one per code point (a ligature or a shaped cluster would break the correspondence with
    /// the fragment offsets) and every advance is positive (a combining mark or a control character
    /// that shaped away has none). Anything odd falls back to measuring each fragment on its own.
    /// Widths from the batched route are not put in the per-word cache: it is the cache a resize
    /// hits, and uncached-but-batched is still cheaper than a dictionary lookup per word for text
    /// being measured for the first time.
    /// </para>
    /// </remarks>
    internal float[] MeasureRunWidths(string text, int[] starts, int[] lengths)
    {
        var widths = new float[starts.Length];
        MeasureRunWidths(text, starts, lengths, starts.Length, widths);
        return widths;
    }

    /// <summary>
    /// The same measurement writing into <paramref name="widths"/> for the first
    /// <paramref name="count"/> entries of the fragment arrays, so repeated batches can reuse the
    /// buffers instead of allocating them per flush.
    /// </summary>
    internal void MeasureRunWidths(string text, int[] starts, int[] lengths, int count, float[] widths)
    {
        if (count < BatchMinFragmentCount)
        {
            FillWidthsSingularly(text, starts, lengths, widths, 0, count);
            return;
        }

        // Text the primary face covers needs no run split. The runs are also not cached here: the
        // text was assembled for this one measurement, so a cache entry would never be read again.
        if (_coversAscii && IsAscii(text))
        {
            if (text.IndexOf('\r') >= 0 ||
                !TryMeasureRun(_font, text, starts, lengths, widths, 0, count, 0))
            {
                FillWidthsSingularly(text, starts, lengths, widths, 0, count);
            }

            return;
        }

        var runs = BuildTextRuns(text);
        for (int i = 0; i < runs.Length; i++)
        {
            MeasureRunBatch(text, runs[i], starts, lengths, count, widths);
        }
    }

    private void FillWidthsSingularly(string text, int[] starts, int[] lengths, float[] widths, int first, int count)
    {
        for (int i = first; i < first + count; i++)
        {
            widths[i] = MeasureWidth(text.AsSpan(starts[i], lengths[i]).ToString());
        }
    }

    /// <summary>
    /// Fills the widths of the fragments that fall in one face-run, from a single glyph-advance call
    /// over that run's slice of the text, or measurement-by-measurement where the run cannot be read
    /// back that way.
    /// </summary>
    private void MeasureRunBatch(string text, TextRun run, int[] starts, int[] lengths, int total, float[] widths)
    {
        int runStart = run.Start;
        int runEnd = runStart + run.Length;
        int first = IndexOfStart(starts, total, runStart);
        int count = 0;
        while (first + count < total && starts[first + count] < runEnd)
        {
            count++;
        }

        if (count == 0)
        {
            return;
        }

        // Fragments wholly inside this run batch together. A fragment that straddles the run's end
        // was not drawn by one face, so it - and anything the batched read cannot do - measures on
        // its own below.
        int batched = 0;
        while (batched < count && starts[first + batched] + lengths[first + batched] <= runEnd)
        {
            batched++;
        }

        var runText = run.Text;
        if (batched == 0 || runText.IndexOf('\r') >= 0 ||
            !TryMeasureRun(run.Font, runText, starts, lengths, widths, first, batched, runStart))
        {
            FillWidthsSingularly(text, starts, lengths, widths, first, count);
            return;
        }

        if (batched < count)
        {
            FillWidthsSingularly(text, starts, lengths, widths, first + batched, count - batched);
        }
    }

    /// <summary>
    /// Reads the widths of <paramref name="count"/> fragments out of one glyph-advance call over
    /// their face-run, or returns false where the advances cannot be read that way.
    /// </summary>
    /// <remarks>
    /// Fragment boundaries are offsets in UTF-16 code units while advances are per code point, so
    /// the walk advances through both together, once: advances[i] is the advance of the i-th code
    /// point, and a surrogate pair is one glyph spanning two code units. A fragment's width is the
    /// sum of the advances its code points cover. A carriage return in the run also fails here - it
    /// is not part of any fragment - and the caller measures singly.
    /// </remarks>
    private static bool TryMeasureRun(SKFont font, string runText, int[] starts, int[] lengths, float[] widths, int first, int count, int runStart)
    {
        var advances = font.GetGlyphWidths(runText);
        if (advances.Length != CodePointCount(runText) || !AllAdvancesPositive(advances))
        {
            return false;
        }

        int glyph = 0;
        int offset = 0;

        for (int i = 0; i < count; i++)
        {
            int fragmentStart = starts[first + i] - runStart;
            int fragmentEnd = fragmentStart + lengths[first + i];

            if (!AdvanceGlyphs(runText, advances.Length, fragmentStart, ref glyph, ref offset))
            {
                return false;
            }

            int glyphStart = glyph;
            if (!AdvanceGlyphs(runText, advances.Length, fragmentEnd, ref glyph, ref offset))
            {
                return false;
            }

            float width = 0f;
            for (int g = glyphStart; g < glyph; g++)
            {
                width += advances[g];
            }

            widths[first + i] = width;
        }

        return true;
    }

    /// <summary>
    /// Advances the walk over the code points up to <paramref name="target"/> code units into the
    /// run, or returns false where the target falls between the halves of a surrogate pair - a
    /// boundary no fragment covering whole code points can have.
    /// </summary>
    private static bool AdvanceGlyphs(string runText, int glyphCount, int target, ref int glyph, ref int offset)
    {
        while (offset < target)
        {
            if (glyph >= glyphCount || offset >= runText.Length)
            {
                return false;
            }

            offset += char.IsHighSurrogate(runText[offset]) && offset + 1 < runText.Length && char.IsLowSurrogate(runText[offset + 1]) ? 2 : 1;
            glyph++;
        }

        return offset == target;
    }

    /// <summary>The index of the first fragment starting at <paramref name="offset"/>, or <paramref name="count"/> if there is none.</summary>
    private static int IndexOfStart(int[] starts, int count, int offset)
    {
        int lo = 0;
        int hi = count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (starts[mid] < offset)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    /// <summary>How many code points a string has - a surrogate pair is one, not two.</summary>
    private static int CodePointCount(string value)
    {
        int points = value.Length;
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsLowSurrogate(value[i]))
            {
                points--;
            }
        }

        return points;
    }

    /// <summary>
    /// Whether every glyph in a run has a positive advance. A zero advance - a combining mark, a
    /// control character that shaped away - means the code point does not occupy room of its own and
    /// the run is measured fragment by fragment instead.
    /// </summary>
    private static bool AllAdvancesPositive(float[] advances)
    {
        for (int i = 0; i < advances.Length; i++)
        {
            if (advances[i] <= 0f)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Measures <paramref name="text"/> by adding up the widths of the runs its characters fall into,
    /// so a character the primary face does not cover is measured with the face that draws it.
    /// </summary>
    private float MeasureByFace(string text)
    {
        // Text the primary face plainly covers - printable ASCII in a font that has it - is measured
        // in one call and never becomes a run at all, so the common string pays nothing for a feature
        // it does not use. Everything else goes through the split, whose result is cached.
        if (_coversAscii && IsAscii(text))
        {
            return _font.MeasureText(text);
        }

        var runs = TextRuns(text);

        // A single run drawn by a fallback face is not measured with the primary font: that would
        // report the width of a row of boxes instead of the width of what is drawn.
        if (runs.Length == 1 && ReferenceEquals(runs[0].Font, _font))
        {
            return _font.MeasureText(text);
        }

        float width = 0f;
        foreach (var run in runs)
        {
            width += run.Font.MeasureText(run.Text);
        }

        return width;
    }

    /// <summary>The text split into runs that one face can draw, in order.</summary>
    /// <param name="text">The text to split. An empty string splits into nothing.</param>
    /// <remarks>
    /// This is the seam that keeps drawing and measuring in agreement: a fallback face with different
    /// advances would otherwise be drawn in one place and measured in another, which puts carets,
    /// selection and line breaks at the wrong character. The split is cached by string, so a frame
    /// that redraws the same text pays a dictionary lookup rather than a scan.
    /// </remarks>
    internal TextRun[] TextRuns(string text)
    {
        if (text.Length == 0)
        {
            return Array.Empty<TextRun>();
        }

        lock (_gate)
        {
            if (_runs.TryGetValue(text, out var known))
            {
                return known;
            }
        }

        // The split stays outside the lock: it reaches the fallback caches, which take the same
        // lock, and two threads splitting different strings is worth letting run in parallel.
        var runs = BuildTextRuns(text);

        lock (_gate)
        {
            if (_runs.Count >= RunCacheLimit)
            {
                _runs.Clear();
            }

            _runs[text] = runs;
        }

        return runs;
    }

    /// <summary>How many faces <paramref name="text"/> needs, which is what a test of the split asserts.</summary>
    internal int TextRunCount(string text) => TextRuns(text).Length;

    private TextRun[] BuildTextRuns(string text)
    {
        // The common case is text the primary face covers, and it has to cost one pass and no
        // allocation, because this runs on the measure path.
        if (!NeedsFallback(text))
        {
            return new[] { new TextRun(0, text.Length, text, _font) };
        }

        var runs = new List<TextRun>(2);
        int runStart = 0;
        var runFont = _font;

        for (int i = 0; i < text.Length;)
        {
            int codePoint = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])
                ? char.ConvertToUtf32(text[i], text[i + 1])
                : text[i];
            int width = codePoint > char.MaxValue ? 2 : 1;

            var font = FontForCodePoint(codePoint);
            if (!ReferenceEquals(font, runFont))
            {
                if (i > runStart)
                {
                    runs.Add(new TextRun(runStart, i - runStart, text.Substring(runStart, i - runStart), runFont));
                }

                runStart = i;
                runFont = font;
            }

            i += width;
        }

        runs.Add(new TextRun(runStart, text.Length - runStart, text.Substring(runStart, text.Length - runStart), runFont));
        return runs.ToArray();
    }

    /// <summary>
    /// True when some character of <paramref name="text"/> has no glyph in the primary face, which is
    /// the only case that needs a split.
    /// </summary>
    /// <remarks>
    /// The answer comes from one native call for the whole string rather than one per character: a
    /// long line measured for the first time is exactly where a per-character call shows up, and this
    /// runs on the measure path. A zero glyph anywhere - control characters include - sends the string
    /// to the careful check, which is only reached by text that actually needs a second face.
    /// </remarks>
    private bool NeedsFallback(string text)
    {
        // Every face this library is asked to draw with covers printable ASCII; a face that does not
        // (a CJK-only file, say) is checked at construction and stays on the general path. This is the
        // single most common string in any UI, so it costs one managed scan and no native call.
        if (_coversAscii && IsAscii(text))
        {
            return false;
        }

        var glyphs = _font.GetGlyphs(text);
        for (int i = 0; i < glyphs.Length; i++)
        {
            if (glyphs[i] == 0)
            {
                return NeedsFallbackPerCharacter(text);
            }
        }

        return false;
    }

    private static bool IsAscii(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] >= 0x80)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAscii(string text, int start, int length)
    {
        for (int i = start; i < start + length; i++)
        {
            if (text[i] >= 0x80)
            {
                return false;
            }
        }

        return true;
    }

    private static bool CoversAscii(SKFont font)
    {
        var glyphs = font.GetGlyphs(AsciiProbe);
        for (int i = 0; i < glyphs.Length; i++)
        {
            if (glyphs[i] == 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The precise check: control characters are never drawn and need no face, and a surrogate pair is
    /// one code point rather than two missing glyphs.
    /// </summary>
    private bool NeedsFallbackPerCharacter(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char character = text[i];
            if (character < ' ')
            {
                continue;
            }

            if (char.IsSurrogate(character) || _font.GetGlyph(character) == 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The font that draws <paramref name="codePoint"/>: this one, or the face that covers it.</summary>
    private SKFont FontForCodePoint(int codePoint)
    {
        if (_font.GetGlyph(codePoint) != 0)
        {
            return _font;
        }

        return FallbackFontFor(codePoint) ?? _font;
    }

    private SKFont? FallbackFontFor(int codePoint)
    {
        lock (_gate)
        {
            if (_coverage.TryGetValue(codePoint, out var known))
            {
                return known;
            }
        }

        var font = ResolveCoveringFont(codePoint);

        lock (_gate)
        {
            // Past the limit a code point is resolved again on each measure rather than pinned: the cache
            // exists for the characters a document actually uses, and text with more than that is not a
            // hot path worth an unbounded table.
            if (_coverage.Count < FallbackCacheLimit)
            {
                _coverage[codePoint] = font;
            }
        }

        return font;
    }

    /// <summary>
    /// The font for the face the platform offers for <paramref name="codePoint"/>, reusing the one
    /// already made for that family and style, or null when nothing covers the character.
    /// </summary>
    private SKFont? ResolveCoveringFont(int codePoint)
    {
        var face = SKFontManager.Default.MatchCharacter(
            FamilyForFallback(),
            _style,
            null,
            codePoint);

        if (face is null || face == SKTypeface.Empty)
        {
            face?.Dispose();
            return null;
        }

        // The platform returns a new wrapper for the same physical face on every query, so the
        // identity that matters for a run is the family and style, not the wrapper.
        var key = (face.FamilyName ?? string.Empty, face.FontStyle.Weight, face.FontStyle.Slant);

        lock (_gate)
        {
            if (_faceFonts.TryGetValue(key, out var existing))
            {
                face.Dispose();
                return existing.GetGlyph(codePoint) != 0 ? existing : null;
            }

            var font = CreateRunFont(face);
            if (font.GetGlyph(codePoint) == 0)
            {
                // A platform can hand back a face that still has no glyph for the character. Drawing with
                // it would be no better than the box it replaces, so it is refused and the primary face
                // keeps the character, exactly as it did before there was any fallback.
                font.Dispose();
                face.Dispose();
                return null;
            }

            _faceFonts[key] = font;
            _ownedFaces.Add(face);
            return font;
        }
    }

    /// <summary>
    /// The family to search from: this font's own, so the platform prefers its fallbacks, or null for
    /// the system default family when the face reports none.
    /// </summary>
    /// <remarks>
    /// A registered family's own name is unknown to the platform, so the search starts from the
    /// system default - which is what happened when the same face was loaded from a file directly.
    /// </remarks>
    private string? FamilyForFallback()
    {
        var family = _font.Typeface?.FamilyName;
        return string.IsNullOrEmpty(family) ? null : family;
    }

    /// <summary>A font at this font's size and settings, drawing with a fallback face.</summary>
    private SKFont CreateRunFont(SKTypeface face)
    {
        var font = new SKFont(face, _key.Size)
        {
            Subpixel = true,
            Edging = SKFontEdging.Antialias,
        };

        // A registered face has its layout settings mirrored so the fallback does not silently
        // measure differently from the face it is standing in for on this platform alone.
        if (_fixedFace)
        {
            font.LinearMetrics = true;
            font.Hinting = SKFontHinting.None;
            font.BaselineSnap = false;
        }

        return font;
    }

    /// <summary>
    /// Draws <paramref name="text"/> with its baseline at <paramref name="baseline"/>, switching face
    /// where the primary face has no glyph, so text from another script is legible instead of a row
    /// of missing-glyph boxes.
    /// </summary>
    /// <param name="canvas">The canvas to draw into.</param>
    /// <param name="text">The text to draw. Nothing is drawn for an empty string.</param>
    /// <param name="x">The left edge, or the alignment point, of the drawn text.</param>
    /// <param name="baseline">The y coordinate of the baseline.</param>
    /// <param name="paint">The paint, which owns the colour.</param>
    /// <param name="alignment">How <paramref name="x"/> is interpreted, which is the text align Skia takes.</param>
    /// <remarks>
    /// The advances come from the same run split <see cref="MeasureWidth"/> uses, so a caret placed at
    /// a measured width lands where the glyphs were drawn.
    /// </remarks>
    internal void DrawText(
        SKCanvas canvas,
        string text,
        float x,
        float baseline,
        SKPaint paint,
        SKTextAlign alignment = SKTextAlign.Left)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (_coversAscii && IsAscii(text) && alignment == SKTextAlign.Left)
        {
            canvas.DrawText(text, x, baseline, SKTextAlign.Left, _font, paint);
            return;
        }

        var runs = TextRuns(text);
        if (runs.Length == 1 && ReferenceEquals(runs[0].Font, _font) && alignment == SKTextAlign.Left)
        {
            canvas.DrawText(text, x, baseline, SKTextAlign.Left, _font, paint);
            return;
        }

        if (alignment != SKTextAlign.Left)
        {
            float width = MeasureWidth(text);
            x -= alignment switch
            {
                SKTextAlign.Center => width / 2f,
                SKTextAlign.Right => width,
                _ => 0f,
            };
        }

        foreach (var run in runs)
        {
            canvas.DrawText(run.Text, x, baseline, SKTextAlign.Left, run.Font, paint);
            x += run.Font.MeasureText(run.Text);
        }
    }

    /// <summary>
    /// Draws the slice <paramref name="source"/>[<paramref name="start"/>..<paramref name="start"/> +
    /// <paramref name="length"/>] without cutting a string out of it for the glyph path.
    /// </summary>
    /// <remarks>
    /// A fragment of a rich label is a word or a space inside a span's text, and most of them are
    /// plain ASCII in the primary face. That case goes through the glyph run directly - the same
    /// positions the string overload would build - so laying a label out does not have to allocate a
    /// string per word just to paint it. Anything else falls back to the string overload, which
    /// splits across fallback faces and handles alignment.
    /// </remarks>
    internal void DrawText(SKCanvas canvas, string source, int start, int length, float x, float baseline, SKPaint paint)
    {
        if (length <= 0)
        {
            return;
        }

        if (_coversAscii && IsAscii(source, start, length) &&
            DrawAsciiSlice(canvas, source, start, length, x, baseline, paint))
        {
            return;
        }

        DrawText(canvas, source.Substring(start, length), x, baseline, paint);
    }

    private bool DrawAsciiSlice(SKCanvas canvas, string source, int start, int length, float x, float baseline, SKPaint paint)
    {
        const int StackLimit = 128;
        Span<ushort> glyphStorage = length <= StackLimit ? stackalloc ushort[StackLimit] : new ushort[length];
        Span<SKPoint> positionStorage = length <= StackLimit ? stackalloc SKPoint[StackLimit] : new SKPoint[length];
        var glyphs = glyphStorage[..length];
        var positions = positionStorage[..length];

        _font.GetGlyphs(source.AsSpan(start, length), glyphs);
        for (int i = 0; i < glyphs.Length; i++)
        {
            if (glyphs[i] == 0)
            {
                return false;
            }
        }

        _font.GetGlyphPositions(glyphs, positions, SKPoint.Empty);
        var builder = new SKTextBlobBuilder();
        builder.AddPositionedRun(glyphs, _font, positions);
        using var blob = builder.Build();
        if (blob is null)
        {
            return false;
        }

        canvas.DrawText(blob, x, baseline, paint);
        return true;
    }

    /// <summary>
    /// One stretch of a string that a single face draws: where it starts in the source, how long it
    /// is, and the font that draws it.
    /// </summary>
    internal readonly struct TextRun
    {
        internal TextRun(int start, int length, string text, SKFont font)
        {
            Start = start;
            Length = length;
            Text = text;
            Font = font;
        }

        /// <summary>Offset of the run's first character in the string it came from.</summary>
        internal int Start { get; }

        /// <summary>Number of characters in the run.</summary>
        internal int Length { get; }

        /// <summary>This run's slice of the source, which is the whole string when there is one run.</summary>
        internal string Text { get; }

        /// <summary>The font that draws this run.</summary>
        internal SKFont Font { get; }
    }
}
