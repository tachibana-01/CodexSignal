using System.Text.Json;
using static CodexSignal.Telemetry.TokenSnapshot;

namespace CodexSignal.Telemetry;

internal sealed class TurnAccounting
{
    private const int TurnHistoryLimit = 32;
    private const int ResponseHistoryLimit = 2048;
    private static readonly TokenUsageBreakdown Zero = new(0, 0, 0, 0, 0);
    private readonly List<Turn> _turns = [];
    private readonly RecentKeys _startedTurns = new(TurnHistoryLimit * 2);
    private readonly RecentKeys _measuredRoots = new(TurnHistoryLimit * 2);
    private readonly RecentKeys _responses = new(ResponseHistoryLimit);
    private Start? _pendingForkStart;
    private Start? _historicalStart;
    private string? _unverifiedUserTurn;
    private TokenUsageBreakdown? _historicalBaseline;
    private readonly Dictionary<string, string?> _openStarts = new(StringComparer.Ordinal);
    private bool _unscopedHistoryUnsafe;
    private bool _needsForkOwnership;
    private TokenUsageBreakdown? _legacyCounter;
    private Request? _producer;
    private string? _executingTurn;
    private long? _newestComposerStart;

    internal TokenUsageBreakdown? SessionUsage { get; private set; }
    internal TurnUsageSnapshot? Current => _unverifiedUserTurn is not null || _turns.Count == 0 ? null : _turns[^1].Snapshot;
    internal TurnUsageSnapshot? Previous => _unverifiedUserTurn is null && _turns.Count > 1 && !_turns[^2].Disputed &&
        _turns[^2].Status != TurnUsageStatus.InProgress
        ? _turns[^2].Snapshot : null;

    internal void RestoreSessionBaseline(TokenUsageBreakdown? baseline) => SessionUsage ??= baseline;

    internal void Reset(bool forked)
    {
        _turns.Clear();
        _startedTurns.Clear();
        _measuredRoots.Clear();
        _responses.Clear();
        _pendingForkStart = null;
        _historicalStart = null;
        _unverifiedUserTurn = null;
        _historicalBaseline = null;
        _openStarts.Clear();
        // Early fork counters omit thread IDs and can describe copied parent history.
        _unscopedHistoryUnsafe = forked;
        _needsForkOwnership = forked;
        _legacyCounter = null;
        _producer = null;
        _executingTurn = null;
        _newestComposerStart = null;
        SessionUsage = null;
    }

    internal void Observe(Entry entry)
    {
        switch (entry)
        {
            case Start start:
                ObserveStart(start);
                break;
            case End end:
                if (end.RootId is not null && _openStarts.TryGetValue(end.Id, out var root) &&
                    end.RootId != (root ?? end.Id))
                {
                    if (Find(end.Id) is { HistoricalCounters: true } conflicting) DisputeBoundary(conflicting);
                    if (_historicalStart?.Id == end.Id) _historicalStart = null;
                    break; // A conflicting end cannot establish isolation for a later turn.
                }
                _openStarts.Remove(end.Id);
                if (_executingTurn == end.Id) _executingTurn = null;
                if (_historicalStart?.Id == end.Id) _historicalStart = null;
                if ((end.RootId is null || end.RootId == end.Id) && Find(end.Id) is { Status: TurnUsageStatus.InProgress } ended)
                    ended.Finish(end.Status, end.At);
                break;
            case UserItem user:
                if (_historicalStart?.Id == user.Id)
                {
                    DiscardHistoryAcrossGap(user.Id);
                    _unverifiedUserTurn = user.Id;
                }
                break;
            case Request request:
                ObserveRequest(request);
                break;
            case Counter counter:
                ObserveCounter(counter);
                break;
            case Rollback rollback:
                // A rollback cannot tell us whether an unproven interaction counted
                // among the removed turns. Keep the remaining display conservative.
                if (_unverifiedUserTurn is not null && rollback.Turns is not 0)
                {
                    _turns.Clear();
                    _unverifiedUserTurn = null;
                }
                int removed = (int)Math.Min(rollback.Turns ?? _turns.Count, _turns.Count);
                _turns.RemoveRange(_turns.Count - removed, removed);
                _pendingForkStart = null;
                _historicalStart = null;
                _executingTurn = null;
                InvalidateLegacy();
                break;
            case Compacted:
                InvalidateLegacy();
                break;
        }
    }

    private Turn? Find(string id) => _turns.FindLast(turn => turn.Id == id);

    private void ObserveStart(Start start)
    {
        if ((start.IsComposer || start.IsHistoricalCandidate) && start.StartedAt < _newestComposerStart) return;
        if (!_startedTurns.Add(start.Id)) return;
        bool isolated = !_unscopedHistoryUnsafe && _openStarts.Count == 0;
        if (_openStarts.Count < TurnHistoryLimit) _openStarts[start.Id] = start.RootId;
        else _unscopedHistoryUnsafe = true;
        if (_executingTurn is string executing && Find(executing) is { } active) active.LegacyBroken = true;
        _executingTurn = start.Id;
        _historicalStart = start.IsHistoricalCandidate ? start : null;
        _historicalBaseline = start.IsHistoricalCandidate && isolated ? _legacyCounter : null;
        if (!start.IsComposer) return;
        if (start.StartedAt is not null) _newestComposerStart = start.StartedAt;

        if (_needsForkOwnership && !start.HasThreadId)
        {
            _pendingForkStart = start;
            return;
        }
        if (start.HasThreadId) _needsForkOwnership = false;
        AddTurn(start.Id, _legacyCounter);
    }

    private void AddTurn(string id, TokenUsageBreakdown? baseline, bool historicalCounters = false)
    {
        DiscardHistoryAcrossGap(id);
        _unverifiedUserTurn = null;
        _turns.Add(new Turn(id, baseline, historicalCounters));
        if (_turns.Count > TurnHistoryLimit) _turns.RemoveAt(0);
    }

    private void DiscardHistoryAcrossGap(string nextTurn)
    {
        if (_unverifiedUserTurn is not null && _unverifiedUserTurn != nextTurn) _turns.Clear();
    }

    private void ObserveRequest(Request request)
    {
        if (!_responses.Add(request.ResponseId)) return;
        var total = ValidSessionUsage(request);
        if (total is not null && _producer?.ThreadUsage is { } preceding && !AtLeast(total, preceding)) return;
        if (_executingTurn is string executing && request.RootId != executing)
        {
            _historicalBaseline = null;
            if (Find(executing) is { HistoricalCounters: true } interleaved) interleaved.LegacyBroken = true;
        }
        if (request.RootId != request.Id && Find(request.Id) is { HistoricalCounters: true } contradictory)
            DisputeBoundary(contradictory);
        if (_historicalStart is { } start && request.Id == start.Id)
        {
            // Older clients omitted composer attribution. A same-thread UserMessage must
            // precede the first owned root response before this can be called a user turn.
            if (_unverifiedUserTurn == start.Id && request.RootId == start.Id && total is not null)
            {
                AddTurn(start.Id, null);
                if (start.StartedAt is not null) _newestComposerStart = start.StartedAt;
                _needsForkOwnership = false;
                _pendingForkStart = null;
            }
            _historicalStart = null;
        }
        if (_needsForkOwnership)
        {
            if (_pendingForkStart is { } pending && pending.Id == request.RootId)
                AddTurn(pending.Id, null);
            _pendingForkStart = null;
            _needsForkOwnership = false;
        }

        Request? prior = _producer;
        _producer = request;
        if (total is not null && (SessionUsage is null || AtLeast(total, SessionUsage)))
            SessionUsage = total;

        bool firstForRoot = _measuredRoots.Add(request.RootId);
        if (Find(request.RootId) is not { } turn) return;
        bool startedAfterUsage = !turn.NativeSeen && !firstForRoot;
        turn.NativeSeen = true;
        TokenUsageBreakdown? raw = request.Raw;
        TokenUsageBreakdown? expected = prior?.Id == request.Id ? Add(prior.TurnUsage, raw) : raw;
        TokenUsageBreakdown? combined = Add(turn.NativeUsage ?? Zero, raw);
        if (startedAfterUsage || (prior?.Id == request.Id && prior.RootId != request.RootId) ||
            expected is null || expected != request.TurnUsage || combined is null ||
            (prior?.ThreadUsage is { } previousThread && Add(previousThread, raw) != request.ThreadUsage))
        {
            turn.NativeBroken = true;
            return;
        }
        turn.NativeUsage = combined;
    }

    private void DisputeBoundary(Turn turn)
    {
        turn.Disputed = true;
        if (turn == _turns[^1]) _unverifiedUserTurn = turn.Id;
    }

    private void ObserveCounter(Counter counter)
    {
        if (_needsForkOwnership) return;
        bool compatible = _executingTurn is string executing && (counter.TurnId is null || counter.TurnId == executing) &&
            (counter.RootId is null || counter.RootId == executing);
        if (!compatible && _executingTurn is { } conflicting)
        {
            _historicalBaseline = null;
            if (Find(conflicting) is { } activeTurn) activeTurn.LegacyBroken = true;
        }
        if (counter.Total is { } value && _legacyCounter == value) return;

        TokenUsageBreakdown? before = _legacyCounter;
        TokenUsageBreakdown? after = counter.Total;
        _legacyCounter = counter.Raw is { TotalTokens: > 0 } ? after : null;
        if (_historicalStart is { } pending)
        {
            // These old events identify no request. One uninterrupted, isolated user turn
            // and an exact five-field delta against a *prior* baseline establish the first increment.
            if (_unverifiedUserTurn != pending.Id) _historicalStart = null; // activity before UserMessage
            else if (compatible && _historicalBaseline is not null && _historicalBaseline == before &&
                counter.Raw is { TotalTokens: > 0 } raw && after is not null && Add(before, raw) == after)
            {
                AddTurn(pending.Id, before, historicalCounters: true);
                if (pending.StartedAt is not null) _newestComposerStart = pending.StartedAt;
                _historicalStart = null;
            }
            _historicalBaseline = null; // never rebase midway through an uncertain turn
        }
        if (_executingTurn is not string id || Find(id) is not { Status: TurnUsageStatus.InProgress } active || active.NativeSeen)
            return;

        if (active.LegacyBroken || active.Baseline is null || before is null || after is null ||
            counter.Raw is not { TotalTokens: > 0 } measured || Add(before, measured) != after || !AtLeast(after, active.Baseline))
        {
            active.LegacyBroken = true;
            return;
        }
        var baseline = active.Baseline;
        active.LegacyUsage = new(after.InputTokens - baseline.InputTokens, after.OutputTokens - baseline.OutputTokens,
            after.TotalTokens - baseline.TotalTokens, after.CachedInputTokens - baseline.CachedInputTokens,
            after.ReasoningTokens - baseline.ReasoningTokens);
    }

    private void InvalidateLegacy()
    {
        _legacyCounter = null;
        _historicalBaseline = null;
        if (_executingTurn is string id && Find(id) is { } turn) turn.LegacyBroken = true;
    }

    private static bool AtLeast(TokenUsageBreakdown greater, TokenUsageBreakdown lesser) =>
        greater.InputTokens >= lesser.InputTokens && greater.OutputTokens >= lesser.OutputTokens &&
        greater.TotalTokens >= lesser.TotalTokens && greater.CachedInputTokens >= lesser.CachedInputTokens &&
        greater.ReasoningTokens >= lesser.ReasoningTokens;

    private static TokenUsageBreakdown? Add(TokenUsageBreakdown? left, TokenUsageBreakdown? right)
    {
        if (left is null || right is null || left.TotalTokens > long.MaxValue - right.TotalTokens) return null;
        return new(left.InputTokens + right.InputTokens, left.OutputTokens + right.OutputTokens,
            left.TotalTokens + right.TotalTokens, left.CachedInputTokens + right.CachedInputTokens,
            left.ReasoningTokens + right.ReasoningTokens);
    }

    internal static Entry? Read(string? type, JsonElement payload, Guid session)
    {
        if (type == "token_usage_record") return ReadRequest(payload, session);
        if (!IsInSession(payload, "thread_id", session, required: false) ||
            !IsInSession(payload, "session_id", session, required: false)) return null;
        if (type == "compacted") return new Compacted();
        if (type != "event_msg") return null;

        return StringProperty(payload, "type") switch
        {
            "task_started" => ReadStart(payload),
            "item_completed" when IsInSession(payload, "thread_id", session, required: true) &&
                ObjectProperty(payload, "item") is { } item && StringProperty(item, "type") == "UserMessage" &&
                Key(payload, "turn_id") is string userTurn && (IsUnset(payload, "root_turn_id") ||
                    Key(payload, "root_turn_id") == userTurn) => new UserItem(userTurn),
            "task_complete" => ReadEnd(payload, TurnUsageStatus.Completed),
            "turn_aborted" => ReadEnd(payload, TurnUsageStatus.Aborted),
            "thread_rolled_back" => new Rollback(NonnegativeInteger(payload, "num_turns")),
            "token_count" => ReadCounter(payload),
            _ => null
        };
    }

    private static Counter ReadCounter(JsonElement payload)
    {
        var info = ObjectProperty(payload, "info");
        // A present malformed scope also vetoes the match; only omitted/null scope is historical.
        string? Scope(string name) => IsUnset(payload, name) ? null : Key(payload, name) ?? "";
        return new(info is { } total ? ReadUsage(total, "total_token_usage") : null,
            info is { } raw ? ReadUsage(raw, "last_token_usage") : null, Scope("turn_id"), Scope("root_turn_id"));
    }

    private static Start? ReadStart(JsonElement payload)
    {
        if (Key(payload, "turn_id") is not string id) return null;
        bool composer = Key(payload, "root_turn_id") == id && ObjectProperty(payload, "turn_attribution") is { } source &&
            Key(source, "turn_id") == id && Key(source, "root_turn_id") == id && StringProperty(source, "turn_trigger") == "composer" &&
            IsUnset(source, "parent_turn_id") && IsUnset(source, "initiating_agent_path");
        bool historical = !payload.TryGetProperty("turn_attribution", out _) &&
            (IsUnset(payload, "root_turn_id") || Key(payload, "root_turn_id") == id) &&
            IsUnset(payload, "parent_turn_id") && IsUnset(payload, "initiating_agent_path") && IsUnset(payload, "turn_trigger");
        return new(id, Key(payload, "root_turn_id"), composer, historical, !IsUnset(payload, "thread_id"), NonnegativeInteger(payload, "started_at"));
    }

    private static End? ReadEnd(JsonElement payload, TurnUsageStatus status) =>
        Key(payload, "turn_id") is string id && (IsUnset(payload, "root_turn_id") || Key(payload, "root_turn_id") is not null)
            ? new End(id, status, CompletionTime(payload), Key(payload, "root_turn_id")) : null;

    private static Request? ReadRequest(JsonElement payload, Guid session)
    {
        if (!IsInSession(payload, "thread_id", session, required: true) ||
            !IsInSession(payload, "session_id", session, required: true) ||
            Key(payload, "turn_id") is not string id || Key(payload, "root_turn_id") is not string root ||
            Key(payload, "response_id") is not string response)
            return null;
        return new(id, root, response, ReadUsage(payload, "usage"), ReadUsage(payload, "turn_token_usage"),
            ReadUsage(payload, "thread_token_usage"));
    }

    internal static TokenUsageBreakdown? ReadSessionRecord(JsonElement payload, Guid session) => ValidSessionUsage(ReadRequest(payload, session));

    private static TokenUsageBreakdown? ValidSessionUsage(Request? request) =>
        request is { ThreadUsage: { } total, Raw: { } raw } && AtLeast(total, raw) ? total : null;

    private static TokenUsageBreakdown? ReadUsage(JsonElement value, string key)
    {
        if (ObjectProperty(value, key) is not { } objectValue) return null;
        var read = TokenUsageBreakdown.Read(objectValue);
        return read is { InputTokens: long input, OutputTokens: long output, TotalTokens: long total,
            CachedInputTokens: long cached, ReasoningTokens: long reasoning } &&
            input <= total && total - input == output && cached <= input && reasoning <= output ? read : null;
    }

    private static DateTimeOffset? CompletionTime(JsonElement payload) =>
        NonnegativeInteger(payload, "completed_at") is long when && when <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(when) : null;

    private static string? Key(JsonElement value, string key) => StringProperty(value, key) is { Length: > 0 and <= 256 } id &&
        !string.IsNullOrWhiteSpace(id) ? id : null;

    private static bool IsUnset(JsonElement value, string key) =>
        !value.TryGetProperty(key, out var field) || field.ValueKind == JsonValueKind.Null;

    private static bool IsInSession(JsonElement value, string key, Guid session, bool required) =>
        (!required && IsUnset(value, key)) || (Guid.TryParseExact(StringProperty(value, key), "D", out Guid id) && id == session);

    internal abstract record Entry;
    private sealed record Start(string Id, string? RootId, bool IsComposer, bool IsHistoricalCandidate, bool HasThreadId, long? StartedAt) : Entry;
    private sealed record UserItem(string Id) : Entry;
    private sealed record End(string Id, TurnUsageStatus Status, DateTimeOffset? At, string? RootId) : Entry;
    private sealed record Request(string Id, string RootId, string ResponseId, TokenUsageBreakdown? Raw,
        TokenUsageBreakdown? TurnUsage, TokenUsageBreakdown? ThreadUsage) : Entry;
    private sealed record Counter(TokenUsageBreakdown? Total, TokenUsageBreakdown? Raw, string? TurnId, string? RootId) : Entry;
    private sealed record Rollback(long? Turns) : Entry;
    private sealed record Compacted : Entry;

    private sealed class Turn(string id, TokenUsageBreakdown? baseline, bool historicalCounters)
    {
        internal string Id { get; } = id;
        internal TokenUsageBreakdown? Baseline { get; } = baseline;
        internal bool HistoricalCounters { get; } = historicalCounters;
        internal bool Disputed { get; set; }
        internal TokenUsageBreakdown? NativeUsage { get; set; }
        internal TokenUsageBreakdown? LegacyUsage { get; set; }
        internal bool LegacyBroken { get; set; }
        internal bool NativeSeen { get; set; }
        internal bool NativeBroken { get; set; }
        internal TurnUsageStatus Status { get; private set; }
        internal DateTimeOffset? CompletedAt { get; private set; }
        internal TurnUsageSnapshot Snapshot => new(NativeSeen ? NativeBroken ? null : NativeUsage : LegacyBroken ? null : LegacyUsage,
            Status, CompletedAt) { RootId = Id };

        internal void Finish(TurnUsageStatus status, DateTimeOffset? at)
        {
            Status = status;
            CompletedAt = at;
        }
    }

    // Discover sufficient boundaries backward without retaining all intervening responses in memory.
    internal sealed class ColdScan(bool forked)
    {
        private readonly HashSet<string> _starts = new(StringComparer.Ordinal);
        private long _rewound;
        private bool _uncertainRollback;
        private long? _fallbackBaseline;
        private long? _fallbackNative;
        private long? _oldestStart;
        private long? _historicalReplayFrom;
        private long? _baselineBeforeOldest;
        private long? _replayFrom;

        internal bool Ready => _replayFrom.HasValue;
        internal bool WantsCounter => _fallbackBaseline is null || (_oldestStart is not null && _baselineBeforeOldest is null);
        internal bool WantsNativeBaseline => _oldestStart is null;
        private bool HasAnchors => !forked && !_uncertainRollback && _rewound <= TurnHistoryLimit && _starts.Count >= 2 + _rewound;

        internal void Observe(Entry entry, long offset)
        {
            switch (entry)
            {
                case Start { IsComposer: true } start when _starts.Count < TurnHistoryLimit + 2:
                    _starts.Add(start.Id);
                    _oldestStart = offset;
                    _baselineBeforeOldest = null;
                    break;
                case Start { IsHistoricalCandidate: true }:
                    // Its user message and native receipt must be checked in chronological order.
                    // An unproven start cannot count towards the two confirmed replay anchors.
                    _historicalReplayFrom = offset;
                    break;
                case Rollback { Turns: long removed }:
                    _rewound = Math.Min(TurnHistoryLimit + 1L, _rewound + Math.Min(TurnHistoryLimit + 1L, removed));
                    break;
                case Rollback:
                    _uncertainRollback = true;
                    break;
                case Counter { Total: not null, Raw.TotalTokens: > 0 }:
                    _fallbackBaseline ??= offset;
                    if (_oldestStart is not null) _baselineBeforeOldest ??= offset;
                    if (HasAnchors) _replayFrom = offset;
                    break;
            }
        }

        internal void ObserveNativeBaseline(long offset) => _fallbackNative = offset;

        internal long ReplayFrom(long committed)
        {
            // Old counters are unscoped: establish the baseline and all outstanding
            // execution boundaries before attributing a delta to an isolated user turn.
            if (_historicalReplayFrom is not null) return 0;
            if (_replayFrom is long anchored) return anchored;
            if (forked && _oldestStart is not null) return 0;
            long baseline = _baselineBeforeOldest ?? _oldestStart ?? Math.Min(_fallbackBaseline ?? committed, _fallbackNative ?? committed);
            return baseline;
        }
    }

    private sealed class RecentKeys(int capacity)
    {
        private readonly HashSet<string> _keys = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();
        internal bool Add(string key)
        {
            if (!_keys.Add(key)) return false;
            _order.Enqueue(key);
            if (_order.Count > capacity) _keys.Remove(_order.Dequeue());
            return true;
        }

        internal void Clear()
        {
            _keys.Clear();
            _order.Clear();
        }
    }
}
