using System.Windows;
using System.Windows.Media;
using CodexSignal.Localization;
using CodexSignal.Preferences;
using CodexSignal.Telemetry;

namespace CodexSignal.Windows;

internal enum BindingMode { Unidentified, Automatic, Pinned }
internal enum StripIcon { None, Input, Output, Cache, Context, Reasoning }

internal sealed record StripState(BindingMode Mode, Guid? SessionId, TokenSnapshot? Snapshot,
    bool IsConfirmedBlank = false, bool IsRetained = false)
{
    internal TokenSnapshot? DisplaySnapshot => Mode == BindingMode.Unidentified || IsConfirmedBlank ? null : Snapshot;
    internal string? CoverageNote => DisplaySnapshot?.Delegated switch
    {
        DelegatedCoverage.MainThreadOnly => L.Get("Strip.State.MainOnly"),
        DelegatedCoverage.Included => L.Get("Strip.State.Included"),
        _ => null
    };
    internal string Explanation => L.Get(IsConfirmedBlank ? "Strip.State.Blank" :
        Mode == BindingMode.Unidentified ? "Strip.State.Unidentified" :
        IsRetained ? "Strip.State.Retained" :
        Snapshot is null && Mode == BindingMode.Pinned ? "Strip.State.PinnedWaiting" :
        Snapshot is null ? "Strip.State.Waiting" : "Strip.State.NoMetric");

    internal string MissingUsage(bool turn)
    {
        if (!turn || DisplaySnapshot is null) return Explanation;
        string reason = L.Get(DisplaySnapshot.CurrentTurn switch
        {
            null => "Strip.State.NoTurn",
            { Usage: null, Status: TurnUsageStatus.InProgress } => "Strip.State.TurnInProgress",
            { Usage: null } => "Strip.State.TurnEnded",
            _ => "Strip.State.TurnNoMetric"
        });
        return IsRetained ? $"{reason} · {Explanation}" : reason;
    }
}

internal sealed record StripPart(StripIcon Icon, string Text, string Tooltip, double Left, double Width, bool Accent = false);
internal sealed record StripLayout(StripPart[] Parts, double Width, double? ChevronLeft)
{
    internal const double IconAndSpace = 16;
    private const double TightGap = 4;
    private const double ComfortableGap = 12;
    private const double Margin = 4;
    private const double ChevronAndSpace = 14;
    private const double FontSize = 12;
    private static readonly Typeface Font = new(new FontFamily("Segoe UI Variable Text, Segoe UI, Global User Interface"),
        FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    internal static StripLayout? Measure(StripState state, double available, double pixelsPerDip, ProductSettings preferences)
    {
        var fields = new List<(StripIcon Icon, string Text, string Tooltip, double Width, bool Accent)>();
        bool pinned = state.Mode == BindingMode.Pinned;
        bool turn = preferences.Scope == UsageScope.Turn;
        bool mainOnly = state.DisplaySnapshot?.Delegated == DelegatedCoverage.MainThreadOnly;
        string scopeHint = DisclosureTooltip(preferences.Scope);
        string sourceHint = pinned ? L.Get("Strip.Hint.Pinned") + " · " + scopeHint : scopeHint;
        string? coverage = state.CoverageNote;
        if (coverage is not null) sourceHint += " · " + coverage;
        bool hasMarker = turn || pinned || mainOnly;
        string marker = hasMarker ? Marker(false) : "";
        if (hasMarker) Add(StripIcon.None, marker, sourceHint, accent: true);
        TokenSnapshot? snapshot = state.DisplaySnapshot;
        TokenUsageBreakdown? usage = turn ? snapshot?.CurrentTurn?.Usage : snapshot?.SessionUsage;
        if (preferences.ShowInput) AddNumber(StripIcon.Input, L.Get(turn ? "Strip.Metric.TurnInput" : "Strip.Metric.SessionInput"),
            state.IsConfirmedBlank ? 0 : usage?.InputTokens);
        if (preferences.ShowOutput) AddNumber(StripIcon.Output, L.Get(turn ? "Strip.Metric.TurnOutput" : "Strip.Metric.SessionOutput"),
            state.IsConfirmedBlank ? 0 : usage?.OutputTokens);
        if (preferences.ShowCache) AddPercent(StripIcon.Cache, L.Get(turn ? "Strip.Metric.TurnCache" : "Strip.Metric.SessionCache"),
            state.IsConfirmedBlank ? 0 : usage?.CacheHitRate);
        if (preferences.ShowContext || !preferences.HasVisibleMetrics)
            AddPercent(StripIcon.Context, L.Get("Strip.Metric.Context"), state.IsConfirmedBlank ? 1 : snapshot?.ContextRemaining);
        if (preferences.ShowReasoning)
            AddNumber(StripIcon.Reasoning, L.Get(turn ? "Strip.Metric.TurnReasoning" : "Strip.Metric.SessionReasoning"),
                state.IsConfirmedBlank ? 0 : usage?.ReasoningTokens, L.Get("Strip.Hint.Reasoning"));
        double fieldSpace = TightGap;
        foreach (StripIcon removable in new[] { StripIcon.Reasoning, StripIcon.Cache, StripIcon.Output, StripIcon.Input })
        {
            if (Width() <= available || fields.Count(field => field.Icon != StripIcon.None) <= 1) break;
            fields.RemoveAll(field => field.Icon == removable);
        }

        // Preserve a hit target and meaningful content in a gap too small for the standard row.
        if (Width() > available)
        {
            var compact = fields.Last();
            string shortMarker = hasMarker ? Marker(true) : "";
            if (turn)
            {
                foreach (string fittedMarker in new[] { marker, shortMarker })
                {
                    double markerWidth = Math.Ceiling(Text(fittedMarker, Brushes.Black, pixelsPerDip).WidthIncludingTrailingWhitespace);
                    double contentWidth = markerWidth + TightGap + compact.Width;
                    if (contentWidth > available) continue;
                    double inset = Math.Min(Margin, (available - contentWidth) / 2);
                    return new StripLayout([
                        new StripPart(StripIcon.None, fittedMarker, sourceHint, inset, markerWidth, true),
                        new StripPart(compact.Icon, compact.Text, compact.Tooltip, inset + markerWidth + TightGap, compact.Width)
                    ], contentWidth + inset * 2, null);
                }
            }
            string[] candidates = hasMarker
                ? [marker, shortMarker, L.Get(turn ? "Strip.Marker.ShortTurn" :
                    mainOnly ? "Strip.Marker.ShortMainOnly" : "Strip.Marker.ShortPinned"), turn ? "↳" : "…"]
                : [compact.Text, "…"];
            foreach (string text in candidates)
            {
                double textWidth = Math.Ceiling(Text(text, Brushes.Black, pixelsPerDip).WidthIncludingTrailingWhitespace);
                if (textWidth > available) continue;
                double inset = Math.Min(Margin, (available - textWidth) / 2);
                string tooltip = $"{sourceHint} · {compact.Tooltip}";
                return new StripLayout([new StripPart(StripIcon.None, text, tooltip, inset, textWidth, turn || pinned)],
                    textWidth + inset * 2, null);
            }
            return null;
        }

        if (fields.Count > 1)
            fieldSpace += Math.Clamp(Math.Floor((available - Width()) / (fields.Count - 1)),
                0, ComfortableGap - TightGap);
        double left = Margin;
        var parts = fields.Select(field =>
        {
            var part = new StripPart(field.Icon, field.Text, field.Tooltip, left, field.Width, field.Accent);
            left += field.Width + fieldSpace;
            return part;
        }).ToArray();
        return new StripLayout(parts, Width(), left - fieldSpace + 6);

        double Width() => fields.Sum(field => field.Width) + (fields.Count - 1) * fieldSpace + 2 * Margin + ChevronAndSpace;

        string Marker(bool compact) => string.Join(compact ? "·" : " · ", new[]
        {
            pinned ? L.Get(compact ? "Strip.Marker.ShortPinned" : "Strip.Marker.Pinned") : null,
            turn ? L.Get(compact ? "Strip.Marker.ShortTurn" : "Strip.Marker.Turn") : null,
            mainOnly ? L.Get(compact ? "Strip.Marker.ShortMainOnly" : "Strip.Marker.MainOnly") : null
        }.OfType<string>());

        void Add(StripIcon icon, string text, string tooltip, bool accent = false)
        {
            double width = Math.Ceiling(Text(text, Brushes.Black, pixelsPerDip).WidthIncludingTrailingWhitespace);
            fields.Add((icon, text, tooltip, width + (icon == StripIcon.None ? 0 : IconAndSpace), accent));
        }

        void AddNumber(StripIcon icon, string label, long? value, string? note = null)
        {
            string tooltip = value is long number ? Describe($"{label}  {number.ToString("N0", L.Culture)}") : $"{label}  {state.MissingUsage(turn)}";
            if (coverage is not null) tooltip += " · " + coverage;
            Add(icon, value is long count ? TokenFormat.Compact(count) : "—",
                note is null ? tooltip : $"{tooltip} · {note}");
        }

        void AddPercent(StripIcon icon, string label, double? value)
        {
            if (value is double rate)
            {
                string description = icon == StripIcon.Context && !state.IsConfirmedBlank
                    ? L.Get("Strip.Metric.ContextSnapshot") : label;
                string tooltip = Describe($"{description}  {rate.ToString("P2", L.Culture)}");
                if (icon != StripIcon.Context && coverage is not null) tooltip += " · " + coverage;
                Add(icon, Percent(rate), tooltip);
            }
            else Add(icon, "—", $"{label}  {state.MissingUsage(turn && icon != StripIcon.Context)}");
        }

        string Describe(string value) => state.IsConfirmedBlank || state.IsRetained ? $"{value} · {state.Explanation}" : value;
    }

    internal static string DisclosureTooltip(UsageScope scope) =>
        L.Get(scope == UsageScope.Turn ? "Strip.Hint.Turn" : "Strip.Hint.Session");

    // The spaces between metrics belong to their nearest field so small icons are easy to hover.
    internal int FieldAt(double x)
    {
        for (int i = 0; i < Parts.Length; i++)
        {
            double end = Parts[i].Left + Parts[i].Width;
            double? next = i + 1 < Parts.Length ? Parts[i + 1].Left : ChevronLeft;
            if (next is null || x < (end + next) / 2) return i;
        }
        return Parts.Length; // disclosure arrow
    }

    internal static string Percent(double fraction) =>
        (fraction * 100).ToString("0.#", L.Culture) + "%";

    internal static FormattedText Text(string value, Brush brush, double pixelsPerDip) =>
        new(value, L.Culture, FlowDirection.LeftToRight, Font, FontSize, brush, pixelsPerDip);
}

internal sealed record OverlayColors(Brush Text, Brush Secondary, Brush Panel, Brush Border,
    Brush Accent, Brush Track, Brush MutedSurface)
{
    internal static readonly OverlayColors Light = new(Brush("#272B29"), Brush("#5A615D"), Brush("#FDFDFC"),
        Brush("#D5DAD6"), Brush("#306C5C"), Brush("#D6E2DC"), Brush("#F2F5F2"));
    internal static readonly OverlayColors Dark = new(Brush("#EEF1ED"), Brush("#B6BDB7"), Brush("#232623"),
        Brush("#474D47"), Brush("#9DCEB9"), Brush("#495850"), Brush("#2C312D"));

    private static Brush Brush(string value)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        brush.Freeze();
        return brush;
    }
}

internal sealed class StripDrawing(StripLayout layout, OverlayColors colors, double pixelsPerDip,
    bool expanded, double? remaining) : FrameworkElement
{
    internal bool Expanded => expanded;
    internal void Update(StripLayout next, OverlayColors palette, double dpi, double? context)
    {
        bool repaint = colors != palette || pixelsPerDip != dpi || remaining != context ||
            layout.ChevronLeft != next.ChevronLeft || layout.Parts.Length != next.Parts.Length;
        for (int i = 0; !repaint && i < layout.Parts.Length; i++)
        {
            var a = layout.Parts[i];
            var b = next.Parts[i];
            repaint = a.Icon != b.Icon || a.Text != b.Text || a.Left != b.Left || a.Accent != b.Accent;
        }
        layout = next;
        colors = palette;
        pixelsPerDip = dpi;
        remaining = context;
        if (repaint) InvalidateVisual();
    }

    internal void SetExpanded(bool value)
    {
        if (expanded == value) return;
        expanded = value;
        InvalidateVisual();
    }
    private int _hovered = -1;
    internal void Highlight(int index)
    {
        if (_hovered == index) return;
        _hovered = index;
        InvalidateVisual();
    }

    private static readonly IReadOnlyDictionary<StripIcon, Geometry> Icons = new Dictionary<StripIcon, Geometry>
    {
        [StripIcon.Input] = Shape("M 6,1.5 V 8 M 3.3,5.4 L 6,8.1 8.7,5.4 M 2,10.5 H 10"),
        [StripIcon.Output] = Shape("M 6,8 V 1.5 M 3.3,4.3 L 6,1.6 8.7,4.3 M 2,10.5 H 10"),
        [StripIcon.Cache] = Shape("M 1.9,3.1 C 1.9,0.6 10.1,0.6 10.1,3.1 C 10.1,5.6 1.9,5.6 1.9,3.1 V 8.9 C 1.9,11.4 10.1,11.4 10.1,8.9 V 3.1 M 1.9,6 C 1.9,8.5 10.1,8.5 10.1,6"),
        [StripIcon.Reasoning] = Shape("M 4.4,8.5 C 4.4,6.7 2.5,6.5 2.5,4.4 A 3.5,3.5 0 1 1 9.5,4.4 C 9.5,6.5 7.6,6.7 7.6,8.5 Z M 4.8,10.7 H 7.2")
    };
    private static readonly Geometry Up = Shape("M 1,6 L 4,3 7,6");
    private static readonly Geometry Down = Shape("M 1,3 L 4,6 7,3");

    protected override void OnRender(DrawingContext drawing)
    {
        var pen = Stroke(colors.Secondary);
        var active = Stroke(colors.Accent);
        for (int i = 0; i < layout.Parts.Length; i++)
        {
            StripPart part = layout.Parts[i];
            bool highlighted = _hovered == i || part.Accent;
            double textLeft = part.Left;
            if (part.Icon != StripIcon.None)
            {
                drawing.PushTransform(new TranslateTransform(part.Left, (ActualHeight - 12) / 2));
                if (part.Icon == StripIcon.Context)
                    DrawRemaining(drawing, remaining);
                else
                    drawing.DrawGeometry(null, highlighted ? active : pen, Icons[part.Icon]);
                drawing.Pop();
                textLeft += StripLayout.IconAndSpace;
            }
            var text = StripLayout.Text(part.Text, highlighted ? colors.Accent : colors.Secondary, pixelsPerDip);
            drawing.DrawText(text, new Point(textLeft, (ActualHeight - text.Height) / 2));
        }
        if (layout.ChevronLeft is double chevronLeft)
        {
            drawing.PushTransform(new TranslateTransform(chevronLeft, (ActualHeight - 9) / 2));
            drawing.DrawGeometry(null, expanded || _hovered == layout.Parts.Length ? active : pen, expanded ? Down : Up);
            drawing.Pop();
        }
    }

    private void DrawRemaining(DrawingContext drawing, double? fraction)
    {
        const double radius = 4.25;
        var center = new Point(6, 6);
        drawing.DrawEllipse(null, new Pen(colors.Track, 1.8), center, radius, radius);
        if (fraction is not double value)
        {
            drawing.DrawLine(Stroke(colors.Secondary), new Point(4.6, 6), new Point(7.4, 6));
            return;
        }
        var fill = new Pen(colors.Accent, 1.8);
        if (value >= 1) drawing.DrawEllipse(null, fill, center, radius, radius);
        else if (value > 0)
        {
            var arc = new StreamGeometry();
            using (var path = arc.Open())
            {
                double angle = value * Math.Tau;
                path.BeginFigure(new Point(6, 6 - radius), false, false);
                path.ArcTo(new Point(6 + radius * Math.Sin(angle), 6 - radius * Math.Cos(angle)),
                    new Size(radius, radius), 0, value > 0.5, SweepDirection.Clockwise, true, false);
            }
            drawing.DrawGeometry(null, fill, arc);
        }
    }

    private static Pen Stroke(Brush color) => new(color, 1.25)
    {
        StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
    };

    private static Geometry Shape(string path)
    {
        var geometry = Geometry.Parse(path);
        geometry.Freeze();
        return geometry;
    }
}
