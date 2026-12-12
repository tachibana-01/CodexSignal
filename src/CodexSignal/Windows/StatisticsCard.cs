using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Markup;
using CodexSignal.Localization;
using CodexSignal.Telemetry;

namespace CodexSignal.Windows;

internal sealed class StatisticsCard : Border
{
    private const string Missing = "—";
    private const string AnnotationSeparator = " · ";
    private static readonly FontFamily CardFont = new("Segoe UI");
    // Only views visited in this opening, for one immutable snapshot and model.
    private readonly Dictionary<DetailScope, StackPanel> _views = [];
    private StripState? _state;
    private string? _model;

    internal ScrollViewer Scroll { get; }
    internal OverlayColors Palette { get; }
    internal bool HasPicker { get; }

    internal StatisticsCard(OverlayColors colors, bool hasPicker, DetailScope scope, Action<DetailScope> choose)
    {
        Language = XmlLanguage.GetLanguage(L.Culture.IetfLanguageTag);
        Palette = colors;
        UseLayoutRounding = true;
        HasPicker = hasPicker;
        var dock = new DockPanel();
        if (hasPicker)
        {
            var picker = new ScopePicker(scope, colors, choose);
            DockPanel.SetDock(picker, Dock.Bottom);
            dock.Children.Add(picker);
        }
        Scroll = new ScrollViewer
        {
            Focusable = false, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        dock.Children.Add(Scroll);
        Background = colors.Panel;
        BorderBrush = colors.Border;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(12);
        Child = dock;
    }

    internal void ShowScope(StripState state, string currentModel, DetailScope scope)
    {
        if (_state != state || _model != currentModel)
        {
            _views.Clear();
            _state = state;
            _model = currentModel;
        }
        if (!_views.TryGetValue(scope, out var body))
        {
            body = new StackPanel { Margin = new Thickness(14, 12, 14, 13) };
            Populate(body, state, currentModel, scope);
            _views.Add(scope, body);
        }
        Scroll.Content = body;
    }

    private void Populate(StackPanel body, StripState state, string currentModel, DetailScope scope)
    {
        OverlayColors colors = Palette;
        bool blank = state.IsConfirmedBlank;
        TokenSnapshot? snapshot = state.DisplaySnapshot;
        string status = state.Mode switch
        {
            BindingMode.Pinned => L.Get("Detail.StatusPinned"),
            BindingMode.Unidentified => L.Get("Detail.StatusUnknown"),
            _ when blank => L.Get("Detail.StatusBlank"),
            _ => L.Get("Detail.StatusAuto")
        };
        body.Children.Add(Text(status, 12, colors.Secondary, FontWeights.SemiBold));

        bool turn = scope == DetailScope.Turn;
        string? explanation = blank
            ? (turn ? L.Get("Detail.BlankTurn") : L.Get("Detail.BlankSession")) : state.Mode switch
        {
            BindingMode.Unidentified => L.Get("Detail.WaitingForIdentity"),
            BindingMode.Pinned when snapshot is null => L.Get("Detail.WaitingForPinned"),
            _ when snapshot is null || state.IsRetained => state.Explanation,
            _ when turn && snapshot.CurrentTurn?.Usage is null => state.MissingUsage(true),
            _ when scope == DetailScope.Session && snapshot is { InputTokens: null, OutputTokens: null, TotalTokens: null }
                => L.Get("Detail.NoSessionTotal"),
            _ => null
        };
        if (explanation is not null)
            body.Children.Add(Text(explanation, 11, colors.Secondary, margin: new Thickness(0, 3, 0, 0)));
        if (scope is DetailScope.Session or DetailScope.Turn && state.CoverageNote is string coverage)
            body.Children.Add(Text(coverage, 11, colors.Secondary, margin: new Thickness(0, 3, 0, 0)));

        if (scope == DetailScope.Timing)
        {
            if (snapshot is not null) AddTimings(body, snapshot, colors);
            else AddEmpty(body, L.Get("Detail.NoTimings"), L.Get("Detail.NoTimingsHint"), colors);
            return;
        }
        bool request = scope == DetailScope.Request;
        TokenUsageBreakdown? usage = scope switch
        {
            DetailScope.Request => snapshot?.RecentRequest,
            DetailScope.Turn => snapshot?.CurrentTurn?.Usage,
            _ => snapshot?.SessionUsage
        };
        if (request && usage is null)
        {
            AddEmpty(body, L.Get("Detail.NoRequest"), L.Get("Detail.NoRequestHint"), colors);
            return;
        }

        long? total = blank ? 0 : usage?.TotalTokens;
        string heading = scope switch
        {
            DetailScope.Request => L.Get("Detail.RequestTokens"),
            DetailScope.Turn when snapshot?.CurrentTurn is { } current => L.Format("Detail.TurnTokensStatus", TurnStatus(current.Status)),
            DetailScope.Turn => L.Get("Detail.TurnTokens"),
            _ => L.Get("Detail.TotalTokensHeading")
        };
        body.Children.Add(Text(heading, 11, colors.Secondary,
            margin: new Thickness(0, 11, 0, 0)));
        body.Children.Add(Text(Count(total), 27, total is null ? colors.Secondary : colors.Text, FontWeights.SemiBold));
        body.Children.Add(new Border
        {
            Background = colors.MutedSurface,
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 9, 0, 0),
            Padding = new Thickness(10, 7, 10, 8),
            Child = Pair(Metric(L.Get("Detail.Input"), blank ? 0 : usage?.InputTokens, colors),
                Metric(L.Get("Detail.Output"), blank ? 0 : usage?.OutputTokens, colors))
        });

        double? cacheRate = blank ? 0 : usage?.CacheHitRate;
        body.Children.Add(Row(L.Get("Detail.CacheRate"), Percent(cacheRate), colors, top: 11));
        if (usage is not null)
        {
            body.Children.Add(Row(L.Get("Detail.CacheHits"), Count(usage.CachedInputTokens), colors));
            body.Children.Add(Row(L.Get("Detail.CacheMisses"), Count(usage.UncachedInputTokens), colors));
            body.Children.Add(Row(L.Get("Detail.Reasoning"), Count(usage.ReasoningTokens), colors));
        }

        if (request)
        {
            body.Children.Add(Text(L.Get("Detail.RequestHint"), 11, colors.Secondary,
                margin: new Thickness(0, 10, 0, 0)));
            return;
        }
        if (turn && snapshot is { CurrentTurn: not null, PreviousTurn: { } previous })
        {
            body.Children.Add(Rule(colors));
            string previousHeading = previous.CompletedAt is DateTimeOffset time
                ? L.Format("Detail.PreviousTurnAt", TurnStatus(previous.Status), time.ToLocalTime())
                : L.Format("Detail.PreviousTurn", TurnStatus(previous.Status));
            body.Children.Add(Text(previousHeading, 11, colors.Secondary, FontWeights.SemiBold));
            if (previous.Usage is { } prior)
            {
                body.Children.Add(Row(L.Get("Detail.Total"), Count(prior.TotalTokens), colors));
                body.Children.Add(Row(L.Get("Detail.InputOutput"), $"{Count(prior.InputTokens)} / {Count(prior.OutputTokens)}", colors));
            }
            else body.Children.Add(Text(L.Get("Detail.NoPrevious"), 12, colors.Secondary, margin: new Thickness(0, 3, 0, 0)));
        }
        body.Children.Add(Rule(colors));
        double? remaining = snapshot?.ContextRemaining;
        body.Children.Add(Row(turn ? L.Get("Detail.TurnContextRemaining") : L.Get("Detail.ContextRemaining"), Percent(blank ? 1 : remaining), colors, top: 0,
            valueBrush: remaining is null ? colors.Secondary : colors.Accent));
        if (remaining is double fraction)
            body.Children.Add(Meter(fraction, colors));
        if (snapshot is { ContextUsedTokens: long used, ContextCapacityTokens: > 0 and long capacity })
            body.Children.Add(Row(L.Get("Detail.SnapshotCapacity"), $"{Count(used)} / {Count(capacity)}", colors));

        string? model = state.Mode switch
        {
            BindingMode.Automatic => currentModel,
            BindingMode.Pinned => snapshot?.Model,
            _ => null
        };
        if (!string.IsNullOrWhiteSpace(model))
            body.Children.Add(Row(state.Mode == BindingMode.Pinned ? L.Get("Detail.PinnedModel") : L.Get("Detail.CurrentModel"), model, colors, top: 7));
    }

    private static string TurnStatus(TurnUsageStatus status) => status switch
    {
        TurnUsageStatus.Completed => L.Get("Detail.Completed"),
        TurnUsageStatus.Aborted => L.Get("Detail.Aborted"),
        _ => L.Get("Detail.InProgress")
    };

    private static void AddTimings(StackPanel body, TokenSnapshot snapshot, OverlayColors colors)
    {
        string heading = snapshot.LatestTurnCompletedAt is DateTimeOffset completed
            ? L.Format("Detail.CompletedTurnAt", completed.ToLocalTime()) : L.Get("Detail.CompletedTurn");
        body.Children.Add(Text(heading, 11, colors.Secondary, margin: new Thickness(0, 12, 0, 0)));
        if (snapshot.LatestTurnDuration is not null || snapshot.LatestTurnTimeToFirstToken is not null)
        {
            body.Children.Add(Text(snapshot.LatestTurnDuration is TimeSpan elapsed ? TurnDuration(elapsed) : Missing,
                26, colors.Text, FontWeights.SemiBold));
            body.Children.Add(Row(L.Get("Detail.FirstToken"), snapshot.LatestTurnTimeToFirstToken is TimeSpan first
                ? Duration(first) : Missing, colors));
            body.Children.Add(Text(L.Get("Detail.TimingHint"), 11, colors.Secondary,
                margin: new Thickness(0, 6, 0, 0)));
        }
        else
            body.Children.Add(Text(L.Get("Detail.NoCompletedTiming"), 13, colors.Text, margin: new Thickness(0, 4, 0, 0)));

        if (snapshot.RecentCommandDuration is not null || snapshot.RecentMcpDuration is not null)
        {
            body.Children.Add(Rule(colors));
            body.Children.Add(Text(L.Get("Detail.ToolTiming"), 11, colors.Secondary, FontWeights.SemiBold));
            if (snapshot.RecentCommandDuration is TimeSpan command)
                body.Children.Add(Row(L.Get("Detail.Command"), Duration(command), colors));
            if (snapshot.RecentMcpDuration is TimeSpan mcp)
                body.Children.Add(Row(L.Get("Detail.Mcp"), Duration(mcp), colors));
        }
    }

    private static string TurnDuration(TimeSpan elapsed) => elapsed.TotalMinutes >= 1
        ? L.Format("Detail.MinutesSeconds", (long)elapsed.TotalMinutes, elapsed.Seconds) : Duration(elapsed);

    private static void AddEmpty(StackPanel body, string title, string message, OverlayColors colors)
    {
        body.Children.Add(Text(title, 16, colors.Text, FontWeights.SemiBold, new Thickness(0, 12, 0, 0)));
        body.Children.Add(Text(message, 12, colors.Secondary, margin: new Thickness(0, 5, 0, 0)));
    }

    internal static FrameworkElement Tooltip(string text, OverlayColors colors)
    {
        var body = new StackPanel { Margin = new Thickness(10, 7, 10, 8) };
        int valueStart = text.IndexOf("  ", StringComparison.Ordinal);
        if (valueStart <= 0)
        {
            body.Children.Add(Text(text, 12, colors.Text));
        }
        else
        {
            string label = text[..valueStart];
            string value = text[(valueStart + 2)..];
            int contextEnd = label.IndexOf(AnnotationSeparator, StringComparison.Ordinal);
            if (contextEnd > 0)
            {
                body.Children.Add(Text(label[..contextEnd], 11, colors.Secondary));
                label = label[(contextEnd + AnnotationSeparator.Length)..];
            }

            body.Children.Add(Text(label, 11, colors.Secondary));
            int annotationStart = value.IndexOf(AnnotationSeparator, StringComparison.Ordinal);
            body.Children.Add(Text(annotationStart < 0 ? value : value[..annotationStart],
                13, colors.Text, FontWeights.SemiBold));
            if (annotationStart >= 0)
            {
                body.Children.Add(Text(value[(annotationStart + AnnotationSeparator.Length)..], 11,
                    colors.Secondary, margin: new Thickness(0, 3, 0, 0)));
            }
            if (contextEnd < 0)
                body.Children.Add(Text(L.Get("Detail.ScopeHint"), 10, colors.Secondary, margin: new Thickness(0, 4, 0, 0)));
        }

        var frame = Frame(body, colors, 8);
        frame.Language = XmlLanguage.GetLanguage(L.Culture.IetfLanguageTag);
        frame.MaxWidth = 264;
        return frame;
    }

    private static Border Frame(UIElement content, OverlayColors colors, double corner) => new()
    {
        Background = colors.Panel,
        BorderBrush = colors.Border,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(corner),
        Child = content
    };

    private static TextBlock Text(string text, double size, Brush brush, FontWeight? weight = null,
        Thickness margin = default) => new()
    {
        Text = text,
        FontFamily = CardFont,
        FontSize = size,
        Foreground = brush,
        FontWeight = weight ?? FontWeights.Normal,
        Margin = margin,
        TextWrapping = TextWrapping.Wrap
    };

    private static StackPanel Metric(string label, long? count, OverlayColors colors)
    {
        var metric = new StackPanel();
        metric.Children.Add(Text(label, 11, colors.Secondary));
        metric.Children.Add(Text(Count(count), 15, count is null ? colors.Secondary : colors.Text, FontWeights.SemiBold));
        return metric;
    }

    private static Grid Pair(UIElement first, UIElement second)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.Children.Add(first);
        Grid.SetColumn(second, 2);
        grid.Children.Add(second);
        return grid;
    }

    private static Grid Row(string label, string value, OverlayColors colors, double top = 4, Brush? valueBrush = null)
    {
        var name = Text(label, 11, colors.Secondary);
        var amount = Text(value, 12, valueBrush ?? (value == Missing ? colors.Secondary : colors.Text),
            valueBrush == colors.Accent ? FontWeights.SemiBold : FontWeights.Normal);
        amount.TextAlignment = TextAlignment.Right;
        var row = Pair(name, amount);
        row.Margin = new Thickness(0, top, 0, 0);
        return row;
    }

    private static Border Rule(OverlayColors colors) => new()
    {
        Background = colors.Border,
        Height = 1,
        Margin = new Thickness(0, 9, 0, 8)
    };

    private static Border Meter(double remaining, OverlayColors colors)
    {
        var track = new Border { Background = colors.Track, CornerRadius = new CornerRadius(3), Height = 5,
            Margin = new Thickness(0, 5, 0, 2) };
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(remaining, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - remaining, GridUnitType.Star) });
        columns.Children.Add(new Border { Background = colors.Accent, CornerRadius = new CornerRadius(3) });
        track.Child = columns;
        return track;
    }

    private static string Count(long? value) => value?.ToString("N0", L.Culture) ?? Missing;

    private static string Percent(double? value) => value?.ToString("P2", L.Culture) ?? Missing;

    private static string Duration(TimeSpan value) => value.Ticks switch
    {
        >= TimeSpan.TicksPerSecond => L.Format("Detail.Seconds", (decimal)value.Ticks / TimeSpan.TicksPerSecond),
        > 0 and < 10 => L.Get("Detail.UnderMillisecond"),
        _ => L.Format("Detail.Milliseconds", (decimal)value.Ticks / TimeSpan.TicksPerMillisecond)
    };
}
