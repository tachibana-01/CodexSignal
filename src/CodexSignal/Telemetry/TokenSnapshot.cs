using System.Globalization;
using System.Text.Json;

namespace CodexSignal.Telemetry;

internal enum DelegatedCoverage { None, Included, MainThreadOnly }

internal sealed record TokenSnapshot(
    long? InputTokens,
    long? OutputTokens,
    long? TotalTokens,
    long? CachedInputTokens,
    long? ReasoningTokens,
    long? ContextUsedTokens,
    long? ContextCapacityTokens,
    string? Model = null,
    TimeSpan? RecentCommandDuration = null,
    TimeSpan? RecentMcpDuration = null)
{
    internal DelegatedCoverage Delegated { get; init; }
    public TokenUsageBreakdown SessionUsage => new(InputTokens, OutputTokens, TotalTokens,
        TokenUsageBreakdown.ValidCache(CachedInputTokens, InputTokens),
        TokenUsageBreakdown.ValidReasoning(ReasoningTokens, OutputTokens));
    public TokenUsageBreakdown? RecentRequest { get; init; }
    public TurnUsageSnapshot? CurrentTurn { get; init; }
    public TurnUsageSnapshot? PreviousTurn { get; init; }
    public TimeSpan? LatestTurnDuration { get; init; }
    public TimeSpan? LatestTurnTimeToFirstToken { get; init; }
    public DateTimeOffset? LatestTurnCompletedAt { get; init; }

    public long? UncachedInputTokens => TokenUsageBreakdown.UncachedInput(InputTokens, CachedInputTokens);

    public double? CacheHitRate => TokenUsageBreakdown.HitRate(InputTokens, CachedInputTokens);

    public double? ContextRemaining => ContextUsedTokens is long used && ContextCapacityTokens is > 0
        ? Math.Clamp(1.0 - (double)used / ContextCapacityTokens.Value, 0.0, 1.0)
        : null;

    // Field mapping adapted from CodexTokenOverlay Program.cs:775–843. See THIRD-PARTY-NOTICE.txt.
    public static TokenSnapshot? FromTokenCount(JsonElement payload) => FromTokenCount(payload, out _);

    internal static TokenSnapshot? FromTokenCount(JsonElement payload,
        out (bool Seen, TokenUsageBreakdown? Value) requestObservation)
    {
        requestObservation = default;
        if (ObjectProperty(payload, "info") is not { } info) return null;

        var last = ObjectProperty(info, "last_token_usage");
        var request = last is { } recent ? TokenUsageBreakdown.Read(recent) : null;
        if (request is { IsContextOnly: false }) requestObservation = (true, request.AsMeasuredRequest());
        if (ObjectProperty(info, "total_token_usage") is not { } total) return null;
        long? input = NonnegativeInteger(total, "input_tokens");
        long? output = NonnegativeInteger(total, "output_tokens");
        long? sum = NonnegativeInteger(total, "total_tokens");
        long? cached = NonnegativeInteger(total, "cached_input_tokens");
        long? reasoning = NonnegativeInteger(total, "reasoning_output_tokens");
        long? capacity = NonnegativeInteger(info, "model_context_window");

        // fill_to_context_window replaces the cumulative vector with a context placeholder and records a delta as last use.
        if (sum is > 0 && sum == capacity && input == 0 && output == 0 && cached == 0 && reasoning == 0 &&
            request is { IsContextOnly: true, TotalTokens: not null })
        {
            return new TokenSnapshot(null, null, null, null, null, null, capacity);
        }

        var snapshot = new TokenSnapshot(
            input,
            output,
            sum,
            TokenUsageBreakdown.ValidCache(cached, input),
            TokenUsageBreakdown.ValidReasoning(reasoning, output),
            request?.TotalTokens,
            capacity)
        {
            RecentRequest = requestObservation.Value
        };
        return snapshot is { InputTokens: null, OutputTokens: null, TotalTokens: null,
            CachedInputTokens: null, ReasoningTokens: null, ContextUsedTokens: null, ContextCapacityTokens: null }
            ? null
            : snapshot;
    }

    internal static JsonElement? ObjectProperty(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) &&
        item.ValueKind == JsonValueKind.Object ? item : null;

    internal static string? StringProperty(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) &&
        item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    internal static long? NonnegativeInteger(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.Number &&
        item.TryGetInt64(out long number) && number >= 0 ? number : null;
}

internal enum TurnUsageStatus { InProgress, Completed, Aborted }

internal sealed record TurnUsageSnapshot(TokenUsageBreakdown? Usage, TurnUsageStatus Status, DateTimeOffset? CompletedAt = null)
{
    internal string? RootId { get; init; }
}

internal sealed record TokenUsageBreakdown(
    long? InputTokens, long? OutputTokens, long? TotalTokens, long? CachedInputTokens, long? ReasoningTokens)
{
    public long? UncachedInputTokens => UncachedInput(InputTokens, CachedInputTokens);

    public double? CacheHitRate => HitRate(InputTokens, CachedInputTokens);

    internal static long? UncachedInput(long? input, long? cached) =>
        input is long total && cached is long hit && hit <= total ? total - hit : null;

    internal static double? HitRate(long? input, long? cached) =>
        input is > 0 and long total && cached is long hit && hit <= total ? (double)hit / total : null;

    internal static long? ValidCache(long? cached, long? input) => input is null || cached <= input ? cached : null;

    internal static long? ValidReasoning(long? reasoning, long? output) =>
        output is null || reasoning <= output ? reasoning : null;

    internal static TokenUsageBreakdown Read(JsonElement value) => new(
        TokenSnapshot.NonnegativeInteger(value, "input_tokens"),
        TokenSnapshot.NonnegativeInteger(value, "output_tokens"),
        TokenSnapshot.NonnegativeInteger(value, "total_tokens"),
        TokenSnapshot.NonnegativeInteger(value, "cached_input_tokens"),
        TokenSnapshot.NonnegativeInteger(value, "reasoning_output_tokens"));

    // Context fill and compaction can publish a total with explicitly zero input/output.
    internal bool IsContextOnly => InputTokens == 0 && OutputTokens == 0 && CachedInputTokens is null or 0 &&
        ReasoningTokens is null or 0;

    internal TokenUsageBreakdown? AsMeasuredRequest()
    {
        if (TotalTokens is not > 0 || InputTokens is null || OutputTokens is null ||
            InputTokens > TotalTokens || OutputTokens != TotalTokens - InputTokens)
            return null;
        long? cache = ValidCache(CachedInputTokens, InputTokens);
        long? reasoning = ValidReasoning(ReasoningTokens, OutputTokens);
        return cache == CachedInputTokens && reasoning == ReasoningTokens
            ? this : this with { CachedInputTokens = cache, ReasoningTokens = reasoning };
    }
}

internal static class TokenFormat
{
    // Adapted from CodexTokenOverlay OverlayPresentation.cs:62–67. See THIRD-PARTY-NOTICE.txt.
    public static string Compact(long value) => value switch
    {
        >= 1_000_000_000 => (value / 1_000_000_000d).ToString("0.00", CultureInfo.InvariantCulture) + "B",
        >= 1_000_000 => (value / 1_000_000d).ToString("0.00", CultureInfo.InvariantCulture) + "M",
        >= 1_000 => (value / 1_000d).ToString("0.0", CultureInfo.InvariantCulture) + "k",
        _ => value.ToString("N0", CultureInfo.InvariantCulture)
    };
}
