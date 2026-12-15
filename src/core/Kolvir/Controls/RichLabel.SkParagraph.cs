using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;

namespace Kolvir;

public partial class RichLabel
{
    private static readonly bool SkParagraphSwitch = ReadSkParagraphSwitch();

    // A typical text column width for the background pre-shape. SkParagraph's shaping happens in
    // layout; pre-laying out at a realistic width (rather than an effectively infinite one, which
    // turns many styled spans into one very long line) keeps the worker's line breaking cheap while
    // still letting the UI-thread relayout at the real width reuse the shaped clusters.
    private const float SkParagraphPreMeasureWidth = 480f;

    private SkLayout? _skLayout;
    private Task<SkPrepared?>? _pendingSk;
    private int _pendingSkGeneration;

    // The fragment engine stays the default because measured initial attach is 2-6x faster on the
    // Latin chat labels this control is built for: SkParagraph has to HarfBuzz-shape every style run,
    // while the fragment engine reads cached glyph advances. SkParagraph is opt-in until it wins that
    // benchmark; the companion native and the full parity suite are exercised through this switch.
    private static bool ReadSkParagraphSwitch()
    {
        if (AppContext.TryGetSwitch("Kolvir.RichLabel.SkParagraph", out bool configured))
        {
            return configured;
        }

        string? environment = Environment.GetEnvironmentVariable("KOLVIR_RICHLABEL_SKPARAGRAPH");
        if (environment is null)
        {
            return false;
        }

        return string.Equals(environment, "1", StringComparison.Ordinal) ||
               string.Equals(environment, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(environment, "on", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool SkParagraphRequested => SkParagraphSwitch;

    internal static bool SkParagraphActive => SkParagraphSwitch && SkParagraphNative.IsAvailable;

    internal static string? SkParagraphDiagnostic => SkParagraphNative.Diagnostic;

    // Internal profiling knobs used by tools/richlabel-bench --profile. All accumulators are no-ops
    // unless ProfileTimings is turned on, so the shipping path pays only one predictable branch.
    internal static bool ProfileTimings;
    internal static long ProfileRequestTicks;
    internal static long ProfileCollectionTicks;
    internal static long ProfileCollectionCreateTicks;
    internal static long ProfileBuilderTicks;
    internal static long ProfileAddTicks;
    internal static long ProfileBuildTicks;
    internal static long ProfileLayoutTicks;
    internal static long ProfileFinishTicks;
    internal static long ProfilePaintRecordTicks;
    internal static long ProfilePaintReplayTicks;
    internal static long ProfilePlaceTicks;
    internal static int ProfileRequestCount;
    internal static int ProfileCollectionCreateCount;
    internal static int ProfileCompletionCount;
    internal static int ProfileSpanCount;
    internal static int ProfileLineCount;

    internal static void ResetSkParagraphProfile()
    {
        ProfileRequestTicks = 0;
        ProfileCollectionTicks = 0;
        ProfileCollectionCreateTicks = 0;
        ProfileBuilderTicks = 0;
        ProfileAddTicks = 0;
        ProfileBuildTicks = 0;
        ProfileLayoutTicks = 0;
        ProfileFinishTicks = 0;
        ProfilePaintRecordTicks = 0;
        ProfilePaintReplayTicks = 0;
        ProfilePlaceTicks = 0;
        ProfileRequestCount = 0;
        ProfileCollectionCreateCount = 0;
        ProfileCompletionCount = 0;
        ProfileSpanCount = 0;
        ProfileLineCount = 0;
    }

    private static void AddProfileTicks(ref long field, long start)
    {
        if (ProfileTimings)
        {
            System.Threading.Interlocked.Add(ref field, System.Diagnostics.Stopwatch.GetTimestamp() - start);
        }
    }

    private void DisposeSkLayout()
    {
        _skLayout?.Dispose();
        _skLayout = null;
    }

    private void DiscardPendingSk()
    {
        var pending = _pendingSk;
        _pendingSk = null;
        if (pending is null)
        {
            return;
        }

        if (pending.IsCompletedSuccessfully)
        {
            pending.Result?.Dispose();
        }
        else
        {
            _ = pending.ContinueWith(
                static task =>
                {
                    if (task.IsCompletedSuccessfully)
                    {
                        task.Result?.Dispose();
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private void TryScheduleSkPreMeasure()
    {
        if (!PreMeasureEnabled || _disposed || Parent is null || _skLayout is not null || _pendingSk is not null)
        {
            return;
        }

        foreach (var span in _spans)
        {
            if (span.Control is not null)
            {
                return;
            }
        }

        int length = 0;
        foreach (var span in _spans)
        {
            length += span.Text.Length;
        }

        if (length < PreMeasureMinTextLength)
        {
            return;
        }

        var request = BuildSkRequest(float.PositiveInfinity, measureControls: false, forPreMeasure: true);
        int generation = _premeasureGeneration;
        _pendingSkGeneration = generation;
        _pendingSk = Task.Run(() =>
        {
            try
            {
                return SkParagraphRuntime.PrepareForPreMeasure(request, SkParagraphPreMeasureWidth);
            }
            catch
            {
                return null;
            }
        });
    }

    private SkLayout? EnsureSkLayout(float width)
    {
        if (!SkParagraphActive)
        {
            return null;
        }

        float wrapWidth = NormalizeWrapWidth(width);
        if (_skLayout is not null && !HasInlineControl)
        {
            if (_skLayout.WrapWidth.Equals(wrapWidth))
            {
                return _skLayout;
            }

            if (_skLayout.Paragraph != IntPtr.Zero)
            {
                DiscardPendingSk();
                var relaid = RelayoutSkLayout(_skLayout, wrapWidth);
                if (relaid is not null)
                {
                    return relaid;
                }

                DisposeSkLayout();
            }
        }

        if (HasInlineControl)
        {
            return RebuildSkLayout(wrapWidth);
        }

        var pending = _pendingSk;
        if (pending is not null && _pendingSkGeneration == _premeasureGeneration)
        {
            _pendingSk = null;
            SkPrepared? prepared = null;
            try
            {
                prepared = pending.GetAwaiter().GetResult();
            }
            catch
            {
                prepared = null;
            }

            if (prepared is not null)
            {
                return ReplaceSkLayout(FinishSkLayoutProfiled(prepared, prepared.Request, wrapWidth));
            }
        }
        else if (pending is not null)
        {
            DiscardPendingSk();
        }

        var request = BuildSkRequest(wrapWidth, measureControls: false, forPreMeasure: false);
        var built = SkParagraphRuntime.Prepare(request, wrapWidth);
        if (built is null)
        {
            return null;
        }

        return ReplaceSkLayout(FinishSkLayoutProfiled(built, request, wrapWidth));
    }

    private SkLayout? RebuildSkLayout(float wrapWidth)
    {
        if (!SkParagraphActive)
        {
            return null;
        }

        DiscardPendingSk();
        var request = BuildSkRequest(wrapWidth, measureControls: true, forPreMeasure: false);
        var prepared = SkParagraphRuntime.Prepare(request, wrapWidth);
        if (prepared is null)
        {
            return null;
        }

        return ReplaceSkLayout(FinishSkLayoutProfiled(prepared, request, wrapWidth));
    }

    private SkLayout? ReplaceSkLayout(SkLayout? layout)
    {
        if (ReferenceEquals(_skLayout, layout))
        {
            return layout;
        }

        _skLayout?.Dispose();
        _skLayout = layout;
        return layout;
    }

    private SkLayout? EnsureSkPlaced(out SKRect content)
    {
        content = ContentRect;
        if (content.Width <= 0f || content.Height <= 0f)
        {
            return null;
        }

        var layout = EnsureSkLayout(content.Width);
        if (layout is null)
        {
            return null;
        }

        PlaceSk(layout, content, arrangeControls: false);
        return layout;
    }

    private SkRequest BuildSkRequest(float wrapWidth, bool measureControls, bool forPreMeasure)
    {
        long profileStart = ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var effective = EffectiveFont;
        var spans = new List<SkRequestSpan>(_spans.Count);
        int totalSourceLength = 0;
        foreach (var span in _spans)
        {
            if (span.Control is null)
            {
                totalSourceLength += span.Text.Length;
            }
        }

        var paragraph = new StringBuilder(totalSourceLength);
        var sourceToPara = new int[totalSourceLength + 1];
        var paraCharSource = new List<int>(totalSourceLength);
        int sourceOffset = 0;

        foreach (var span in _spans)
        {
            if (span.Control is { } control)
            {
                var info = new SkRequestSpan
                {
                    Span = span,
                    IsControl = true,
                    SourceStart = sourceOffset,
                    SourceLength = 0,
                    ParaStart = paragraph.Length,
                    ParaLength = 0,
                    InlineAlignment = span.InlineAlignment,
                };

                if (measureControls)
                {
                    var size = MeasureInlineControl(control, wrapWidth);
                    info.ControlWidth = size.Width;
                    info.ControlHeight = size.Height;
                }

                sourceToPara[sourceOffset] = paragraph.Length;
                spans.Add(info);
                continue;
            }

            string text = span.Text;
            var font = ResolveFont(span);
            var style = new SkStyleSnapshot
            {
                Family = font.FamilyName,
                Size = font.Size,
                Weight = font.Weight,
                Italic = font.Italic,
                Color = ResolveSpanColor(span),
                Underline = span.Underline,
                Strikethrough = span.Strikethrough,
                BaselineShift = span.VerticalShift is { IsZero: false } shift ? shift.Resolve(font.Realize()) : 0f,
            };

            int paraStart = paragraph.Length;
            var normalized = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                sourceToPara[sourceOffset + i] = paragraph.Length;
                if (c == '\r')
                {
                    continue;
                }

                paragraph.Append(c);
                paraCharSource.Add(sourceOffset + i);
                normalized.Append(c);
            }

            sourceOffset += text.Length;
            sourceToPara[sourceOffset] = paragraph.Length;

            spans.Add(new SkRequestSpan
            {
                Span = span,
                Text = normalized.ToString(),
                SourceStart = sourceOffset - text.Length,
                SourceLength = text.Length,
                ParaStart = paraStart,
                ParaLength = paragraph.Length - paraStart,
                Style = style,
            });
        }

        var request = new SkRequest
        {
            DefaultFamily = effective.FamilyName,
            DefaultSize = effective.Size,
            Spans = spans,
            ParagraphText = paragraph.ToString(),
            SourceToPara = sourceToPara,
            ParaToSource = paraCharSource.ToArray(),
            SourceLength = totalSourceLength,
        };

        if (ProfileTimings)
        {
            AddProfileTicks(ref ProfileRequestTicks, profileStart);
            System.Threading.Interlocked.Increment(ref ProfileRequestCount);
            System.Threading.Interlocked.Add(ref ProfileSpanCount, spans.Count);
        }

        return request;
    }

    private SkLayout? FinishSkLayoutProfiled(SkPrepared prepared, SkRequest request, float wrapWidth)
    {
        long start = ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var result = FinishSkLayout(prepared, request, wrapWidth);
        AddProfileTicks(ref ProfileFinishTicks, start);
        if (ProfileTimings && result is not null)
        {
            System.Threading.Interlocked.Increment(ref ProfileCompletionCount);
            System.Threading.Interlocked.Add(ref ProfileLineCount, result.Lines.Length);
        }

        return result;
    }

    private SkLayout? FinishSkLayout(SkPrepared prepared, SkRequest request, float wrapWidth)
    {
        IntPtr paragraph = prepared.Paragraph;
        try
        {
            if (!prepared.LayoutWidth.Equals(wrapWidth))
            {
                long layoutStart = ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                SkParagraphNative.ksp_paragraph_layout(paragraph, wrapWidth);
                AddProfileTicks(ref ProfileLayoutTicks, layoutStart);
                prepared.LayoutWidth = wrapWidth;
            }

            if (!ReadSkLines(paragraph, out float width, out float height, out var lines))
            {
                prepared.Dispose();
                return null;
            }

            var rawPlaceholders = Array.Empty<SKRect>();
            if (lines.Length > 0)
            {
                bool hasControl = false;
                foreach (var span in request.Spans)
                {
                    if (span.IsControl)
                    {
                        hasControl = true;
                        break;
                    }
                }

                if (hasControl)
                {
                    int placeholderCount = SkParagraphNative.ksp_paragraph_get_placeholder_rects(paragraph, null, 0);
                    rawPlaceholders = new SKRect[Math.Max(0, placeholderCount)];
                    if (placeholderCount > 0)
                    {
                        var rects = new SkParagraphNative.KspRect[placeholderCount];
                        SkParagraphNative.ksp_paragraph_get_placeholder_rects(paragraph, rects, (nuint)rects.Length);
                        for (int i = 0; i < placeholderCount; i++)
                        {
                            rawPlaceholders[i] = new SKRect(rects[i].Left, rects[i].Top, rects[i].Right, rects[i].Bottom);
                        }
                    }
                }
            }

            return new SkLayout
            {
                Paragraph = paragraph,
                Request = request,
                WrapWidth = wrapWidth,
                Width = width,
                Height = height,
                Lines = lines,
                Spans = BuildSkSpanInfos(request),
                PlaceholderRects = rawPlaceholders,
            };
        }
        catch
        {
            prepared.Dispose();
            return null;
        }
    }

    private SkLayout? RelayoutSkLayout(SkLayout layout, float wrapWidth)
    {
        try
        {
            long layoutStart = ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            SkParagraphNative.ksp_paragraph_layout(layout.Paragraph, wrapWidth);
            AddProfileTicks(ref ProfileLayoutTicks, layoutStart);

            if (!ReadSkLines(layout.Paragraph, out float width, out float height, out var lines))
            {
                return null;
            }

            layout.WrapWidth = wrapWidth;
            layout.Width = width;
            layout.Height = height;
            layout.Lines = lines;
            layout.PlaceholderRects = Array.Empty<SKRect>();
            layout.PlacedValid = false;
            layout.PlacementVersion++;
            layout.PaintRecorded = false;
            layout.PaintRuns = Array.Empty<SkPaintRun>();
            layout.PaintRects = Array.Empty<SkPaintRect>();
            layout.PaintLines = Array.Empty<SkPaintLine>();
            layout.Typefaces.Clear();
            return layout;
        }
        catch
        {
            return null;
        }
    }

    private bool ReadSkLines(IntPtr paragraph, out float width, out float height, out SkLine[] lines)
    {
        width = 0f;
        height = 0f;
        lines = Array.Empty<SkLine>();
        if (SkParagraphNative.ksp_paragraph_get_metrics(paragraph, out var metrics) == 0)
        {
            return false;
        }

        int lineCount = Math.Max(0, metrics.LineCount);
        lines = new SkLine[lineCount];
        if (lineCount <= 0)
        {
            return true;
        }

        var nativeLines = new SkParagraphNative.KspLineMetrics[lineCount];
        SkParagraphNative.ksp_paragraph_get_line_metrics_all(paragraph, nativeLines, (nuint)lineCount);
        float y = 0f;
        float widest = 0f;
        for (int i = 0; i < lineCount; i++)
        {
            ref readonly var line = ref nativeLines[i];
            var placed = new SkLine
            {
                Start = (int)line.Start,
                End = (int)line.End,
                EndExcludingWhitespace = (int)line.EndExcludingWhitespace,
                EndIncludingNewline = (int)line.EndIncludingNewline,
                HardBreak = line.HardBreak != 0,
                Ascent = line.Ascent,
                Descent = line.Descent,
                Height = line.Height,
                Width = line.Width,
                NativeLeft = line.Left,
                NativeTop = line.Baseline - line.Ascent,
                NativeBaseline = line.Baseline,
                Top = y,
            };

            y += placed.Height + _lineSpacing;
            widest = MathF.Max(widest, placed.Width);
            lines[i] = placed;
        }

        height = y - _lineSpacing;
        width = widest;
        if (widest <= 0f && metrics.LongestLine > 0f)
        {
            width = metrics.LongestLine;
        }

        return true;
    }

    private static List<SkSpanInfo> BuildSkSpanInfos(SkRequest request)
    {
        var spanInfos = new List<SkSpanInfo>(request.Spans.Count);
        int placeholderIndex = 0;
        foreach (var span in request.Spans)
        {
            spanInfos.Add(new SkSpanInfo
            {
                Span = span.Span,
                Request = span,
                PlaceholderIndex = span.IsControl ? placeholderIndex++ : -1,
            });
        }

        return spanInfos;
    }

    private void PlaceSk(SkLayout layout, SKRect content, bool arrangeControls)
    {
        if (layout.PlacedValid && layout.PlacedContent == content)
        {
            if (arrangeControls)
            {
                ArrangeSkControls(layout);
            }

            return;
        }

        layout.PlacedContent = content;
        layout.PlacedValid = true;
        layout.PlacementVersion++;

        float blockTop = GetBlockTopSk(layout, content);
        float y = blockTop;
        var lines = layout.Lines;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            line.PlacedTop = y;
            line.ShiftY = y - line.NativeTop;
            float x = content.Left + (TextAlign switch
            {
                ContentAlignment.TopCenter or ContentAlignment.MiddleCenter or ContentAlignment.BottomCenter
                    => (content.Width - line.Width) / 2f,
                ContentAlignment.TopRight or ContentAlignment.MiddleRight or ContentAlignment.BottomRight
                    => content.Width - line.Width,
                _ => 0f,
            });
            line.ShiftX = x - line.NativeLeft;
            y += line.Height + _lineSpacing;
            lines[i] = line;
        }

        layout.PlacedTop = blockTop;
        if (arrangeControls)
        {
            ArrangeSkControls(layout);
        }
    }

    private void ArrangeSkControls(SkLayout layout)
    {
        foreach (var info in layout.Spans)
        {
            if (!info.Request.IsControl || info.Span.Control is not { } control ||
                info.PlaceholderIndex < 0 || info.PlaceholderIndex >= layout.PlaceholderRects.Length)
            {
                continue;
            }

            var rect = SkPlaceRect(layout, layout.PlaceholderRects[info.PlaceholderIndex]);
            control.SetArrangedBounds(rect);
        }
    }

    private static SKRect SkPlaceRect(SkLayout layout, SKRect raw)
    {
        int lineIndex = FindSkLine(layout, (raw.Top + raw.Bottom) / 2f);
        if (lineIndex < 0)
        {
            return raw;
        }

        var line = layout.Lines[lineIndex];
        return new SKRect(raw.Left + line.ShiftX, raw.Top + line.ShiftY, raw.Right + line.ShiftX, raw.Bottom + line.ShiftY);
    }

    private static int FindSkLine(SkLayout layout, float nativeY)
    {
        int best = -1;
        float bestDistance = float.MaxValue;
        for (int i = 0; i < layout.Lines.Length; i++)
        {
            var line = layout.Lines[i];
            float top = line.NativeTop;
            float bottom = line.NativeTop + line.Height;
            if (nativeY >= top - 1f && nativeY <= bottom + 1f)
            {
                return i;
            }

            float distance = nativeY < top ? top - nativeY : nativeY - bottom;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }

        return best;
    }

    private float GetBlockTopSk(SkLayout layout, SKRect content) =>
        content.Top + (TextAlign switch
        {
            ContentAlignment.MiddleLeft or ContentAlignment.MiddleCenter or ContentAlignment.MiddleRight
                => (content.Height - layout.Height) / 2f,
            ContentAlignment.BottomLeft or ContentAlignment.BottomCenter or ContentAlignment.BottomRight
                => content.Height - layout.Height,
            _ => 0f,
        });

    private bool TryGetBaselineSk(SKRect content, out float baseline)
    {
        baseline = 0f;
        var layout = EnsureSkLayout(content.Width);
        if (layout is null || layout.Lines.Length == 0)
        {
            return false;
        }

        baseline = GetBlockTopSk(layout, content) + layout.Lines[0].Top + layout.Lines[0].Ascent;
        return true;
    }

    private bool TryPaintSk(SKCanvas canvas, SKRect content)
    {
        var layout = EnsureSkPlaced(out var placed);
        if (layout is null)
        {
            return false;
        }

        long placeStart = ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        PlaceSk(layout, placed, arrangeControls: false);
        AddProfileTicks(ref ProfilePlaceTicks, placeStart);

        using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        foreach (var info in layout.Spans)
        {
            var span = info.Span;
            if (info.Request.IsControl || (!span.IsMouseOver && !span.IsPressed))
            {
                continue;
            }

            var hoverBack = span.EffectiveHoverBackColor;
            if (hoverBack.Alpha == 0)
            {
                continue;
            }

            fill.Color = span.IsPressed ? WithAlpha(hoverBack, 0x33) : hoverBack;
            foreach (var rect in GetSkSpanRects(layout, info))
            {
                canvas.DrawRoundRect(rect, HighlightRadius, HighlightRadius, fill);
            }
        }

        layout.EnsurePaint();
        long replayStart = ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        DrawSkPaintCommands(canvas, layout, placed);
        AddProfileTicks(ref ProfilePaintReplayTicks, replayStart);
        return true;
    }

    private static void DrawSkPaintCommands(SKCanvas canvas, SkLayout layout, SKRect content)
    {
        var typefaces = layout.Typefaces;
        var runs = layout.PaintRuns;
        for (int r = 0; r < runs.Length; r++)
        {
            var run = runs[r];
            if (run.Glyphs.Length == 0 ||
                !typefaces.TryGetValue(run.TypefaceId, out var typeface) ||
                typeface is null)
            {
                continue;
            }

            var glyphs = run.Glyphs;
            var xs = run.Xs;
            var ys = run.Ys;
            var positions = new SKPoint[glyphs.Length];
            for (int i = 0; i < glyphs.Length; i++)
            {
                positions[i] = new SKPoint(xs[i], ys[i]);
            }

            using var font = new SKFont(typeface, run.FontSize)
            {
                Subpixel = true,
                Edging = SKFontEdging.Antialias,
            };

            using var builder = new SKTextBlobBuilder();
            builder.AddPositionedRun(glyphs, font, positions);
            using var blob = builder.Build();
            if (blob is null)
            {
                continue;
            }

            int lineIndex = FindSkLine(layout, run.OriginY);
            float shiftX = lineIndex >= 0 ? layout.Lines[lineIndex].ShiftX : 0f;
            float shiftY = lineIndex >= 0 ? layout.Lines[lineIndex].ShiftY : 0f;
            using var paint = new SKPaint { Color = FromNativeColor(run.Color), IsAntialias = true };
            canvas.DrawText(blob, run.OriginX + shiftX, run.OriginY + shiftY, paint);
        }

        for (int i = 0; i < layout.PaintRects.Length; i++)
        {
            var rect = layout.PaintRects[i];
            int lineIndex = FindSkLine(layout, (rect.Rect.Top + rect.Rect.Bottom) / 2f);
            float shiftX = lineIndex >= 0 ? layout.Lines[lineIndex].ShiftX : 0f;
            float shiftY = lineIndex >= 0 ? layout.Lines[lineIndex].ShiftY : 0f;
            using var paint = new SKPaint { Color = FromNativeColor(rect.Color), IsAntialias = true, Style = SKPaintStyle.Fill };
            var r = rect.Rect;
            canvas.DrawRect(new SKRect(r.Left + shiftX, r.Top + shiftY, r.Right + shiftX, r.Bottom + shiftY), paint);
        }

        for (int i = 0; i < layout.PaintLines.Length; i++)
        {
            var line = layout.PaintLines[i];
            int lineIndex = FindSkLine(layout, (line.Y0 + line.Y1) / 2f);
            float shiftX = lineIndex >= 0 ? layout.Lines[lineIndex].ShiftX : 0f;
            float shiftY = lineIndex >= 0 ? layout.Lines[lineIndex].ShiftY : 0f;
            using var paint = new SKPaint
            {
                Color = FromNativeColor(line.Color),
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = MathF.Max(0.01f, line.StrokeWidth),
            };
            canvas.DrawLine(line.X0 + shiftX, line.Y0 + shiftY, line.X1 + shiftX, line.Y1 + shiftY, paint);
        }

        static SKColor FromNativeColor(uint color) =>
            new((byte)(color >> 16), (byte)(color >> 8), (byte)color, (byte)(color >> 24));
    }

    private static List<SKRect> GetSkSpanRects(SkLayout layout, SkSpanInfo info)
    {
        if (info.CachedVersion == layout.PlacementVersion && info.CachedRects is not null)
        {
            return info.CachedRects;
        }

        var result = new List<SKRect>();
        if (info.Request.IsControl)
        {
            if (info.PlaceholderIndex >= 0 && info.PlaceholderIndex < layout.PlaceholderRects.Length)
            {
                result.Add(SkPlaceRect(layout, layout.PlaceholderRects[info.PlaceholderIndex]));
            }

            info.CachedRects = result;
            info.CachedVersion = layout.PlacementVersion;
            return result;
        }

        if (info.Request.ParaLength <= 0)
        {
            info.CachedRects = result;
            info.CachedVersion = layout.PlacementVersion;
            return result;
        }

        uint start = (uint)info.Request.ParaStart;
        uint end = (uint)(info.Request.ParaStart + info.Request.ParaLength);
        var raw = SkParagraphRuntime.GetRectsForRange(layout.Paragraph, start, end);
        var placed = new List<SKRect>(raw.Length);
        foreach (var rect in raw)
        {
            placed.Add(SkPlaceRect(layout, rect));
        }

        result = MergeSkRects(placed);
        info.CachedRects = result;
        info.CachedVersion = layout.PlacementVersion;
        return result;
    }

    private static List<SKRect> MergeSkRects(List<SKRect> rects)
    {
        if (rects.Count <= 1)
        {
            return rects;
        }

        rects.Sort(static (a, b) =>
        {
            int top = a.Top.CompareTo(b.Top);
            return top != 0 ? top : a.Left.CompareTo(b.Left);
        });

        var merged = new List<SKRect>(rects.Count);
        foreach (var rect in rects)
        {
            bool combined = false;
            for (int i = merged.Count - 1; i >= 0; i--)
            {
                var existing = merged[i];
                if (MathF.Abs(existing.Top - rect.Top) <= 0.5f &&
                    MathF.Abs(existing.Bottom - rect.Bottom) <= 0.5f &&
                    rect.Left <= existing.Right + 0.5f &&
                    rect.Right >= existing.Left - 0.5f)
                {
                    merged[i] = new SKRect(
                        MathF.Min(existing.Left, rect.Left),
                        MathF.Min(existing.Top, rect.Top),
                        MathF.Max(existing.Right, rect.Right),
                        MathF.Max(existing.Bottom, rect.Bottom));
                    combined = true;
                    break;
                }
            }

            if (!combined)
            {
                merged.Add(rect);
            }
        }

        return merged;
    }

    private TextSpan? SpanAtSk(SkLayout layout, SKPoint point)
    {
        for (int i = layout.Spans.Count - 1; i >= 0; i--)
        {
            var info = layout.Spans[i];
            if (!info.Request.IsControl)
            {
                foreach (var rect in GetSkSpanRects(layout, info))
                {
                    if (Geometry.Contains(rect, point))
                    {
                        return info.Span;
                    }
                }
            }
            else
            {
                foreach (var rect in GetSkSpanRects(layout, info))
                {
                    // Controls receive their own pointer input rather than the label naming the span.
                    _ = rect;
                }
            }
        }

        return null;
    }

    private float GetSelectionOffsetSk(SkLayout layout, SKPoint point)
    {
        if (layout.Lines.Length == 0)
        {
            return 0f;
        }

        int nearest = -1;
        float nearestDistance = float.MaxValue;
        for (int i = 0; i < layout.Lines.Length; i++)
        {
            var line = layout.Lines[i];
            float top = line.PlacedTop;
            float bottom = line.PlacedTop + line.Height;
            float distance = point.Y < top ? top - point.Y : point.Y > bottom ? point.Y - bottom : 0f;
            if (distance < nearestDistance)
            {
                nearestDistance = distance;
                nearest = i;
            }
        }

        if (nearest < 0)
        {
            return 0f;
        }

        var selected = layout.Lines[nearest];
        float nativeX = point.X - selected.ShiftX;
        float nativeY = selected.NativeTop + selected.Height / 2f;
        if (SkParagraphNative.ksp_paragraph_get_glyph_position_at_coordinate(layout.Paragraph, nativeX, nativeY, out int position, out _) == 0)
        {
            return 0f;
        }

        return layout.Request.ParaToSourceOffset(position);
    }

    private void GetSelectionRectsSk(SkLayout layout, int start, int length, List<SKRect> output)
    {
        int end = start + length;
        int paraStart = layout.Request.SourceToParaOffset(start);
        int paraEnd = layout.Request.SourceToParaOffset(end);
        var rects = new List<SKRect>();
        if (paraEnd > paraStart)
        {
            var raw = SkParagraphRuntime.GetRectsForRange(layout.Paragraph, (uint)paraStart, (uint)paraEnd);
            foreach (var rect in raw)
            {
                rects.Add(SkPlaceRect(layout, rect));
            }
        }

        foreach (var info in layout.Spans)
        {
            if (!info.Request.IsControl || info.PlaceholderIndex < 0 ||
                info.PlaceholderIndex >= layout.PlaceholderRects.Length)
            {
                continue;
            }

            if (info.Request.SourceStart > start && info.Request.SourceStart < end)
            {
                output.Add(SkPlaceRect(layout, layout.PlaceholderRects[info.PlaceholderIndex]));
            }
        }

        foreach (var rect in MergeSkRects(rects))
        {
            output.Add(rect);
        }
    }

    private sealed class SkRequest
    {
        public string DefaultFamily = string.Empty;
        public float DefaultSize;
        public List<SkRequestSpan> Spans = new();
        public string ParagraphText = string.Empty;
        public int[] SourceToPara = Array.Empty<int>();
        public int[] ParaToSource = Array.Empty<int>();
        public int SourceLength;

        public int ParaToSourceOffset(int paragraphOffset)
        {
            if (paragraphOffset <= 0)
            {
                return 0;
            }

            if (paragraphOffset >= ParaToSource.Length)
            {
                return SourceLength;
            }

            return ParaToSource[paragraphOffset];
        }

        public int SourceToParaOffset(int sourceOffset)
        {
            if (sourceOffset <= 0 || SourceToPara.Length == 0)
            {
                return 0;
            }

            if (sourceOffset >= SourceToPara.Length)
            {
                return SourceToPara[^1];
            }

            return SourceToPara[sourceOffset];
        }
    }

    private sealed class SkRequestSpan
    {
        public TextSpan Span = null!;
        public bool IsControl;
        public string Text = string.Empty;
        public int SourceStart;
        public int SourceLength;
        public int ParaStart;
        public int ParaLength;
        public InlineAlignment InlineAlignment;
        public float ControlWidth;
        public float ControlHeight;
        public SkStyleSnapshot? Style;
    }

    private sealed class SkStyleSnapshot
    {
        public string Family = string.Empty;
        public float Size;
        public int Weight;
        public bool Italic;
        public SKColor Color;
        public bool Underline;
        public bool Strikethrough;
        public float BaselineShift;
    }

    private sealed class SkPrepared : IDisposable
    {
        public IntPtr Paragraph;
        public SkRequest Request = null!;
        public float LayoutWidth;

        public void Dispose()
        {
            if (Paragraph != IntPtr.Zero)
            {
                SkParagraphNative.ksp_paragraph_destroy(Paragraph);
                Paragraph = IntPtr.Zero;
            }
        }
    }

    private sealed class SkLayout : IDisposable
    {
        public IntPtr Paragraph;
        public SkRequest Request = null!;
        public float WrapWidth;
        public float Width;
        public float Height;
        public SkLine[] Lines = Array.Empty<SkLine>();
        public List<SkSpanInfo> Spans = new();
        public SKRect[] PlaceholderRects = Array.Empty<SKRect>();
        public SKRect PlacedContent;
        public bool PlacedValid;
        public float PlacedTop;
        public int PlacementVersion;
        public SkPaintRun[] PaintRuns = Array.Empty<SkPaintRun>();
        public SkPaintRect[] PaintRects = Array.Empty<SkPaintRect>();
        public SkPaintLine[] PaintLines = Array.Empty<SkPaintLine>();
        public Dictionary<int, SKTypeface?> Typefaces = new();
        public bool PaintRecorded;

        public void EnsurePaint()
        {
            if (PaintRecorded)
            {
                return;
            }

            long profileStart = ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            EnsurePaintCore();
            AddProfileTicks(ref ProfilePaintRecordTicks, profileStart);
        }

        private void EnsurePaintCore()
        {
            if (PaintRecorded)
            {
                return;
            }

            PaintRecorded = true;
            if (Paragraph == IntPtr.Zero)
            {
                return;
            }

            if (SkParagraphNative.ksp_paragraph_record_paint(Paragraph) == 0)
            {
                return;
            }

            var typefaces = new Dictionary<int, SKTypeface?>();
            int typefaceCount = SkParagraphNative.ksp_paragraph_get_typeface_count(Paragraph);
            for (int i = 0; i < typefaceCount; i++)
            {
                if (SkParagraphNative.ksp_paragraph_get_typeface_info(Paragraph, i, out var info, null, 0, out nuint size) == 0)
                {
                    continue;
                }

                var family = new byte[(int)size + 1];
                SkParagraphNative.ksp_paragraph_get_typeface_info(Paragraph, i, out info, family, (nuint)family.Length, out size);
                string familyName = Encoding.UTF8.GetString(family, 0, (int)size);
                typefaces[info.Id] = SkParagraphRuntime.ResolveTypeface(info, familyName);
            }

            int runCount = SkParagraphNative.ksp_paragraph_get_paint_run_count(Paragraph);
            var runs = new SkPaintRun[Math.Max(0, runCount)];
            for (int i = 0; i < runCount; i++)
            {
                if (SkParagraphNative.ksp_paragraph_get_paint_run_info(Paragraph, i, out var info) == 0 || info.GlyphCount <= 0)
                {
                    continue;
                }

                var glyphs = new ushort[info.GlyphCount];
                var xs = new float[info.GlyphCount];
                var ys = new float[info.GlyphCount];
                SkParagraphNative.ksp_paragraph_copy_paint_run_glyphs(Paragraph, i, glyphs, (nuint)glyphs.Length);
                SkParagraphNative.ksp_paragraph_copy_paint_run_positions(Paragraph, i, xs, ys, (nuint)xs.Length);
                runs[i] = new SkPaintRun
                {
                    TypefaceId = info.TypefaceId,
                    Color = info.Color,
                    FontSize = info.FontSize,
                    OriginX = info.OriginX,
                    OriginY = info.OriginY,
                    Glyphs = glyphs,
                    Xs = xs,
                    Ys = ys,
                };
            }

            int rectCount = SkParagraphNative.ksp_paragraph_get_paint_rect_count(Paragraph);
            var rects = new SkPaintRect[Math.Max(0, rectCount)];
            for (int i = 0; i < rectCount; i++)
            {
                if (SkParagraphNative.ksp_paragraph_get_paint_rect(Paragraph, i, out var rect, out uint color) != 0)
                {
                    rects[i] = new SkPaintRect { Rect = new SKRect(rect.Left, rect.Top, rect.Right, rect.Bottom), Color = color };
                }
            }

            int lineCount = SkParagraphNative.ksp_paragraph_get_paint_line_count(Paragraph);
            var lines = new SkPaintLine[Math.Max(0, lineCount)];
            for (int i = 0; i < lineCount; i++)
            {
                if (SkParagraphNative.ksp_paragraph_get_paint_line(Paragraph, i, out float x0, out float y0, out float x1, out float y1, out uint color, out float strokeWidth) != 0)
                {
                    lines[i] = new SkPaintLine { X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, Color = color, StrokeWidth = strokeWidth };
                }
            }

            PaintRuns = runs;
            PaintRects = rects;
            PaintLines = lines;
            Typefaces = typefaces;
        }

        public void Dispose()
        {
            if (Paragraph != IntPtr.Zero)
            {
                SkParagraphNative.ksp_paragraph_destroy(Paragraph);
                Paragraph = IntPtr.Zero;
            }
        }
    }

    private struct SkLine
    {
        public int Start;
        public int End;
        public int EndExcludingWhitespace;
        public int EndIncludingNewline;
        public bool HardBreak;
        public float Ascent;
        public float Descent;
        public float Height;
        public float Width;
        public float NativeLeft;
        public float NativeTop;
        public float NativeBaseline;
        public float Top;
        public float PlacedTop;
        public float ShiftX;
        public float ShiftY;
    }

    private sealed class SkSpanInfo
    {
        public TextSpan Span = null!;
        public SkRequestSpan Request = null!;
        public int PlaceholderIndex = -1;
        public List<SKRect>? CachedRects;
        public int CachedVersion = -1;
    }

    private sealed class SkPaintRun
    {
        public int TypefaceId;
        public uint Color;
        public float FontSize;
        public float OriginX;
        public float OriginY;
        public ushort[] Glyphs = Array.Empty<ushort>();
        public float[] Xs = Array.Empty<float>();
        public float[] Ys = Array.Empty<float>();
    }

    private struct SkPaintRect
    {
        public SKRect Rect;
        public uint Color;
    }

    private struct SkPaintLine
    {
        public float X0;
        public float Y0;
        public float X1;
        public float Y1;
        public uint Color;
        public float StrokeWidth;
    }

    private static class SkParagraphRuntime
    {
        private static readonly object TypefaceGate = new();
        private static readonly Dictionary<string, SKTypeface?> TypefaceCache = new(StringComparer.Ordinal);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (IntPtr Pointer, int Length)> FamilyPointers = new(StringComparer.Ordinal);
        private static readonly uint KspTextStyleSize = (uint)Marshal.SizeOf<SkParagraphNative.KspTextStyle>();

        public static SkPrepared? PrepareForPreMeasure(SkRequest request, float layoutWidth) =>
            Prepare(request, layoutWidth);

        public static SkPrepared? Prepare(SkRequest request, float layoutWidth)
        {
            long profileNow = ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            IntPtr collection = SkParagraphNative.GetCollection();
            if (collection == IntPtr.Zero)
            {
                return null;
            }

            long profileCollection = ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            AddProfileTicks(ref ProfileCollectionTicks, profileNow);

            IntPtr builder = SkParagraphNative.CreateBuilder(
                collection,
                request.DefaultFamily,
                request.DefaultSize,
                0,
                0f);
            if (builder == IntPtr.Zero)
            {
                return null;
            }

            long profileBuilder = ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            AddProfileTicks(ref ProfileBuilderTicks, profileCollection);

            ushort[]? paragraphText = null;
            GCHandle paragraphHandle = default;
            try
            {
                if (request.ParagraphText.Length > 0)
                {
                    paragraphText = ToUtf16(request.ParagraphText);
                    paragraphHandle = GCHandle.Alloc(paragraphText, GCHandleType.Pinned);
                }

                IntPtr paragraphPointer = paragraphHandle.IsAllocated
                    ? paragraphHandle.AddrOfPinnedObject()
                    : IntPtr.Zero;

                long profileAdd = ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                foreach (var span in request.Spans)
                {
                    if (span.IsControl)
                    {
                        if (SkParagraphNative.ksp_builder_add_placeholder(
                                builder,
                                span.ControlWidth,
                                span.ControlHeight,
                                (int)span.InlineAlignment) == 0)
                        {
                            return null;
                        }

                        continue;
                    }

                    if (span.ParaLength == 0)
                    {
                        continue;
                    }

                    var style = span.Style!;
                    var nativeStyle = new SkParagraphNative.KspTextStyle
                    {
                        StructSize = KspTextStyleSize,
                        FontSize = style.Size,
                        Weight = style.Weight,
                        Italic = style.Italic ? 1 : 0,
                        Color = ((uint)style.Color.Alpha << 24) |
                                ((uint)style.Color.Red << 16) |
                                ((uint)style.Color.Green << 8) |
                                style.Color.Blue,
                        Underline = style.Underline ? 1 : 0,
                        Strikethrough = style.Strikethrough ? 1 : 0,
                        BaselineShift = -style.BaselineShift,
                    };

                    var family = GetFamilyPointer(style.Family);
                    IntPtr textPointer = IntPtr.Add(paragraphPointer, span.ParaStart * sizeof(ushort));
                    if (!SkParagraphNative.AddText(
                            builder,
                            textPointer,
                            span.ParaLength,
                            nativeStyle,
                            family.Pointer,
                            family.Length))
                    {
                        return null;
                    }
                }

                long profileBuild = ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                AddProfileTicks(ref ProfileAddTicks, profileAdd);

                IntPtr paragraph = SkParagraphNative.ksp_builder_build(builder);
                if (paragraph == IntPtr.Zero)
                {
                    return null;
                }

                long profileLayout = ProfileTimings ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                AddProfileTicks(ref ProfileBuildTicks, profileBuild);

                try
                {
                    SkParagraphNative.ksp_paragraph_layout(paragraph, layoutWidth);
                }
                catch
                {
                    SkParagraphNative.ksp_paragraph_destroy(paragraph);
                    throw;
                }

                AddProfileTicks(ref ProfileLayoutTicks, profileLayout);

                return new SkPrepared
                {
                    Paragraph = paragraph,
                    Request = request,
                    LayoutWidth = layoutWidth,
                };
            }
            finally
            {
                if (paragraphHandle.IsAllocated)
                {
                    paragraphHandle.Free();
                }

                SkParagraphNative.ksp_builder_destroy(builder);
            }
        }

        private static (IntPtr Pointer, int Length) GetFamilyPointer(string family)
        {
            return FamilyPointers.GetOrAdd(family, static name =>
            {
                byte[] bytes = Encoding.UTF8.GetBytes(name);
                IntPtr pointer = Marshal.AllocHGlobal(bytes.Length + 1);
                Marshal.Copy(bytes, 0, pointer, bytes.Length);
                Marshal.WriteByte(pointer, bytes.Length, 0);
                return (pointer, bytes.Length);
            });
        }

        private static ushort[] ToUtf16(string text)
        {
            var result = new ushort[text.Length];
            for (int i = 0; i < text.Length; i++)
            {
                result[i] = text[i];
            }

            return result;
        }

        public static SKTypeface? ResolveTypeface(SkParagraphNative.KspTypefaceInfo info, string family)
        {
            bool italic = info.Slant != 0;
            string key = info.RegisteredAlias != 0
                ? $"reg|{FontManager.Epoch}|{family}|{info.Weight}|{italic}"
                : $"sys|{family}|{info.Weight}|{info.Width}|{info.Slant}";

            lock (TypefaceGate)
            {
                if (TypefaceCache.TryGetValue(key, out var cached))
                {
                    return cached;
                }

                SKTypeface? typeface = null;
                if (info.RegisteredAlias != 0 &&
                    FontRegistry.Current.TryResolve(family, info.Weight, italic, out var face))
                {
                    using var data = SKData.CreateCopy(face.Data.Span);
                    typeface = SKTypeface.FromData(data);
                }

                typeface ??= SKTypeface.FromFamilyName(
                    string.IsNullOrEmpty(family) ? null : family,
                    new SKFontStyle(info.Weight, info.Width, (SKFontStyleSlant)info.Slant));
                if (typeface is null || typeface == SKTypeface.Empty)
                {
                    typeface = SKTypeface.Default;
                }

                TypefaceCache[key] = typeface;
                return typeface;
            }
        }

        public static SKRect[] GetRectsForRange(IntPtr paragraph, uint start, uint end)
        {
            if (paragraph == IntPtr.Zero || end <= start)
            {
                return Array.Empty<SKRect>();
            }

            int count = SkParagraphNative.ksp_paragraph_get_rects_for_range(paragraph, start, end, 1, null, 0);
            if (count <= 0)
            {
                return Array.Empty<SKRect>();
            }

            var raw = new SkParagraphNative.KspRect[count];
            int written = SkParagraphNative.ksp_paragraph_get_rects_for_range(paragraph, start, end, 1, raw, (nuint)raw.Length);
            if (written <= 0)
            {
                return Array.Empty<SKRect>();
            }

            var result = new SKRect[Math.Min(written, raw.Length)];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = new SKRect(raw[i].Left, raw[i].Top, raw[i].Right, raw[i].Bottom);
            }

            return result;
        }
    }
}
