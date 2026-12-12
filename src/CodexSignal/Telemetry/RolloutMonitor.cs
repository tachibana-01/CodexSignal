using System.Buffers;
using System.IO;
using System.Text.Json;
using static CodexSignal.Telemetry.TokenSnapshot;

namespace CodexSignal.Telemetry;

// One serial polling caller owns the cursor. The first JSONL record must verify the selected ID.
internal sealed class RolloutMonitor(string sessionsRoot)
{
    private const int BlockBytes = 256 * 1024;
    private const int MaxLineBytes = 1024 * 1024;
    private const int TimingLookbackBytes = 1024 * 1024;
    private const int ActivityLookbackBytes = 4 * 1024 * 1024;
    private const int RecentCompletionLimit = 256;
    private const int CheckpointBytes = 128;
    private const string LinkPrefix = "codex://threads/";
    private readonly RolloutStore _store = new(sessionsRoot);
    private static readonly TokenSnapshot EmptyUsage = new(null, null, null, null, null, null, null);
    private readonly byte[] _checkpoint = new byte[CheckpointBytes];
    private readonly MemoryStream _partialLine = new();
    private readonly TurnAccounting _turnAccounting = new();
    private readonly Queue<string> _completionOrder = new();
    private readonly HashSet<string> _completedIds = new(StringComparer.Ordinal);
    private Guid _sessionId;
    private (uint Volume, uint High, uint Low)? _identity;
    private long _lastWrite;
    private (RolloutRevision Revision, bool Verified)? _packed;
    private long _offset;
    private bool _discardPartial;
    private TokenSnapshot? _usage;
    private TokenSnapshot? _published;
    private TokenUsageBreakdown? _coldSessionRecord;
    private string? _model;
    private (bool Seen, TimeSpan? Value) _commandDuration;
    private (bool Seen, TimeSpan? Value) _mcpDuration;
    private (bool Seen, TokenUsageBreakdown? Value) _recentRequest;
    private TurnCompletion? _completedTurn;
    private DateTimeOffset? _latestCompletionTimestamp;

    internal bool FoundVerifiedRollout { get; private set; }

    public static bool TryParseLocalLink(string value, out Guid id)
    {
        id = default;
        var link = value.AsSpan().Trim();
        return link.Length == LinkPrefix.Length + 36 &&
            link.StartsWith(LinkPrefix, StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(link[LinkPrefix.Length..], "D", out id) &&
            id != Guid.Empty;
    }

    public TokenSnapshot? Read(Guid sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        FoundVerifiedRollout = false;
        if (sessionId != _sessionId)
        {
            _sessionId = sessionId;
            Reset();
        }

        try
        {
            using var source = sessionId == Guid.Empty ? null : _store.OpenRoot(sessionId);
            if (source is null)
            {
                Reset();
                return null;
            }
            var revision = RolloutRevision.Read(source);
            if (!CompressedRollout.IsCompressed(source))
            {
                if (_packed.HasValue) Reset();
                return ReadVerifiedStream(source, revision, revision.Length, cancellationToken);
            }

            if (_packed is { } cached && cached.Revision == revision)
            {
                FoundVerifiedRollout = cached.Verified;
                return _published;
            }
            Reset();
            try
            {
                using var expanded = CompressedRollout.Unpack(source, cancellationToken);
                ReadVerifiedStream(expanded, revision, expanded.Length, cancellationToken);
            }
            catch (InvalidDataException)
            {
                // A broken frame stays broken until this file changes.
                Reset();
            }
            if (RolloutRevision.Read(source) != revision) throw new IOException();
            _packed = (revision, FoundVerifiedRollout);
            return _published;
        }
        catch (OperationCanceledException)
        {
            // An interrupted replay has not committed a matching checkpoint.
            Reset();
            throw;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            Reset();
            return null;
        }
    }

    private TokenSnapshot? ReadVerifiedStream(FileStream stream, RolloutRevision revision, long length, CancellationToken cancellationToken)
    {
        if (!HasMatchingHeader(stream, length, _sessionId, out bool forked))
        {
            Reset();
            return null;
        }

        bool scanned = false;
        if (_identity != revision.File || (length == _offset && _lastWrite != revision.Written) ||
            !CheckpointMatches(stream, length))
        {
            Reset();
            _identity = revision.File;
            _turnAccounting.Reset(forked);
            var completedNewestFirst = new List<TurnCompletion>();
            var coldTurns = new TurnAccounting.ColdScan(forked);
            long committed = ReadLatestCompleteRecords(stream, length, completedNewestFirst, coldTurns, cancellationToken);
            _offset = coldTurns.ReplayFrom(committed);
            if (_offset < committed) ReadAppendedBytes(stream, committed, cancellationToken, accountingOnly: true);
            _turnAccounting.RestoreSessionBaseline(_coldSessionRecord);
            for (int i = completedNewestFirst.Count - 1; i >= 0; i--)
                RememberCompletion(completedNewestFirst[i]);
            SaveCheckpoint(stream);
            scanned = true;
        }

        if (length > _offset)
        {
            ReadAppendedBytes(stream, length, cancellationToken);
            SaveCheckpoint(stream);
            scanned = true;
        }

        if (scanned) PublishObservations();
        _lastWrite = revision.Written;
        FoundVerifiedRollout = true;
        return _published;
    }

    private void PublishObservations()
    {
        var turn = _completedTurn;
        var session = _turnAccounting.SessionUsage;
        var current = _turnAccounting.Current;
        if (_usage is null && session is null && current is null && _recentRequest.Value is null && _commandDuration.Value is null &&
            _mcpDuration.Value is null && turn?.Duration is null && turn?.TimeToFirstToken is null)
        {
            _published = null;
            return;
        }

        var snapshot = _usage ?? EmptyUsage;
        var updated = snapshot with
        {
            InputTokens = session?.InputTokens ?? snapshot.InputTokens,
            OutputTokens = session?.OutputTokens ?? snapshot.OutputTokens,
            TotalTokens = session?.TotalTokens ?? snapshot.TotalTokens,
            CachedInputTokens = session?.CachedInputTokens ?? snapshot.CachedInputTokens,
            ReasoningTokens = session?.ReasoningTokens ?? snapshot.ReasoningTokens,
            Model = _model,
            RecentCommandDuration = _commandDuration.Value,
            RecentMcpDuration = _mcpDuration.Value,
            RecentRequest = _recentRequest.Value,
            CurrentTurn = current,
            PreviousTurn = _turnAccounting.Previous,
            LatestTurnDuration = turn?.Duration,
            LatestTurnTimeToFirstToken = turn?.TimeToFirstToken,
            LatestTurnCompletedAt = turn?.CompletedAt
        };
        if (updated != _published) _published = updated;
    }

    private static bool HasMatchingHeader(FileStream stream, long length, Guid id, out bool forked)
    {
        forked = false;
        int limit = (int)Math.Min(MaxLineBytes, length);
        if (limit == 0) return false;
        byte[] bytes = ArrayPool<byte>.Shared.Rent(limit);
        try
        {
            stream.Position = 0;
            int offset = 0;
            while (offset < limit)
            {
                int count = Math.Min(limit - offset, 4096);
                stream.ReadExactly(bytes.AsSpan(offset, count));
                int newline = bytes.AsSpan(offset, count).IndexOf((byte)'\n');
                if (newline >= 0)
                {
                    ReadOnlyMemory<byte> firstLine = bytes.AsMemory(0, offset + newline);
                    if (firstLine.Span.StartsWith("\uFEFF"u8)) firstLine = firstLine[3..];
                    using var document = JsonDocument.Parse(firstLine);
                    var root = document.RootElement;
                    if (StringProperty(root, "type") != "session_meta" ||
                        ObjectProperty(root, "payload") is not { } payload || StringProperty(payload, "source") is not { Length: > 0 } ||
                        !Guid.TryParseExact(StringProperty(payload, "id"), "D", out var found) || found != id) return false;
                    forked = StringProperty(payload, "forked_from_id") is { Length: > 0 } ||
                        StringProperty(payload, "forked_from_thread_id") is { Length: > 0 };
                    return true;
                }
                offset += count;
            }
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    // Reverse tail search adapted from CodexTokenOverlay Program.cs:713–773. A first LF establishes a committed boundary.
    // Search blocks at byte boundaries so split UTF-8 characters and records are never parsed as standalone lines.
    private long ReadLatestCompleteRecords(FileStream stream, long length, List<TurnCompletion> completedNewestFirst,
        TurnAccounting.ColdScan coldTurns, CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BlockBytes);
        try
        {
            long committed = 0;
            long right = length;
            for (long end = length; end > 0; )
            {
                cancellationToken.ThrowIfCancellationRequested();
                long start = Math.Max(0, end - BlockBytes);
                int count = (int)(end - start);
                stream.Position = start;
                stream.ReadExactly(buffer.AsSpan(0, count));
                for (int index = count - 1; index >= 0; index--)
                {
                    if (buffer[index] != (byte)'\n') continue;
                    long delimiter = start + index;
                    if (committed == 0)
                    {
                        committed = delimiter + 1;
                    }
                    else
                    {
                        long lineStart = delimiter + 1;
                        long lineLength = right - lineStart;
                        bool allowActivity = lineStart >= committed - ActivityLookbackBytes;
                        bool allowToolTiming = lineStart >= committed - TimingLookbackBytes;
                        if ((_usage is not null || _coldSessionRecord is not null) && _model is not null && !allowActivity && coldTurns.Ready)
                            return committed;
                        if (lineLength is > 0 and <= MaxLineBytes)
                        {
                            if (right <= end)
                                ParseLine(buffer.AsMemory(index + 1, (int)lineLength), completedNewestFirst,
                                    coldTurns, lineStart, allowActivity, allowToolTiming);
                            else
                                ParseSpanningLine(stream, lineStart, (int)lineLength, completedNewestFirst, coldTurns,
                                    allowActivity, allowToolTiming);
                        }
                    }
                    right = delimiter;
                }
                if ((_usage is not null || _coldSessionRecord is not null) && _model is not null &&
                    start < committed - ActivityLookbackBytes && coldTurns.Ready)
                    return committed;
                end = start;
            }
            return committed;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void ParseSpanningLine(FileStream stream, long start, int size, List<TurnCompletion> completedNewestFirst,
        TurnAccounting.ColdScan coldTurns, bool allowActivity, bool allowToolTiming)
    {
        byte[] line = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            stream.Position = start;
            stream.ReadExactly(line.AsSpan(0, size));
            ParseLine(line.AsMemory(0, size), completedNewestFirst, coldTurns, start, allowActivity, allowToolTiming);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(line);
        }
    }

    private void ReadAppendedBytes(FileStream stream, long length, CancellationToken cancellationToken, bool accountingOnly = false)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BlockBytes);
        try
        {
            stream.Position = _offset;
            while (_offset < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = (int)Math.Min(BlockBytes, length - _offset);
                stream.ReadExactly(buffer.AsSpan(0, count));
                int start = 0;
                while (start < count)
                {
                    int delimiter = buffer.AsSpan(start, count - start).IndexOf((byte)'\n');
                    if (delimiter < 0)
                    {
                        AppendPartial(buffer.AsSpan(start, count - start));
                        break;
                    }

                    if (!_discardPartial && _partialLine.Length == 0)
                    {
                        if (delimiter <= MaxLineBytes)
                            ParseLine(buffer.AsMemory(start, delimiter), accountingOnly: accountingOnly);
                    }
                    else
                    {
                        AppendPartial(buffer.AsSpan(start, delimiter));
                        if (!_discardPartial)
                            ParseLine(_partialLine.GetBuffer().AsMemory(0, (int)_partialLine.Length), accountingOnly: accountingOnly);
                        _partialLine.SetLength(0);
                        _discardPartial = false;
                    }
                    start += delimiter + 1;
                }
                _offset += count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void AppendPartial(ReadOnlySpan<byte> bytes)
    {
        if (_discardPartial) return;
        if (_partialLine.Length + bytes.Length <= MaxLineBytes)
            _partialLine.Write(bytes);
        else
        {
            _partialLine.SetLength(0);
            _discardPartial = true;
        }
    }

    private void ParseLine(ReadOnlyMemory<byte> line, List<TurnCompletion>? completedNewestFirst = null,
        TurnAccounting.ColdScan? coldTurns = null, long lineStart = 0, bool allowActivity = true, bool allowToolTiming = true,
        bool accountingOnly = false)
    {
        bool newestFirst = completedNewestFirst is not null;
        bool wantsToken = !accountingOnly && (!newestFirst || _usage is null || (allowActivity && !_recentRequest.Seen)) &&
            line.Span.IndexOf("\"token_count\""u8) >= 0;
        bool wantsModel = !accountingOnly && (!newestFirst || _model is null) &&
            line.Span.IndexOf("\"turn_context\""u8) >= 0;
        bool wantsTiming = !accountingOnly && allowToolTiming && (!newestFirst || !_commandDuration.Seen || !_mcpDuration.Seen) &&
            line.Span.IndexOf("\"item_completed\""u8) >= 0;
        bool wantsTurn = !accountingOnly && allowActivity && line.Span.IndexOf("\"task_complete\""u8) >= 0;
        bool wantsNativeBaseline = allowActivity && coldTurns?.WantsNativeBaseline == true;
        bool wantsNative = (!newestFirst || _coldSessionRecord is null || wantsNativeBaseline) &&
            line.Span.IndexOf("\"token_usage_record\""u8) >= 0;
        bool wantsNatural = coldTurns is null ?
            wantsNative || wantsToken || wantsTurn || line.Span.IndexOf("\"task_started\""u8) >= 0 ||
            line.Span.IndexOf("\"task_complete\""u8) >= 0 || line.Span.IndexOf("\"turn_aborted\""u8) >= 0 ||
            (line.Span.IndexOf("\"UserMessage\""u8) >= 0 && line.Span.IndexOf("\"item_completed\""u8) >= 0) ||
            line.Span.IndexOf("\"token_count\""u8) >= 0 || line.Span.IndexOf("\"thread_rolled_back\""u8) >= 0 ||
            line.Span.IndexOf("\"compacted\""u8) >= 0 :
            !coldTurns.Ready && (line.Span.IndexOf("\"task_started\""u8) >= 0 ||
            line.Span.IndexOf("\"thread_rolled_back\""u8) >= 0 ||
            (coldTurns.WantsCounter && line.Span.IndexOf("\"token_count\""u8) >= 0));
        if (!wantsToken && !wantsModel && !wantsTiming && !wantsTurn && !wantsNative && !wantsNatural) return;

        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (ObjectProperty(root, "payload") is not { } payload) return;
            string? type = StringProperty(root, "type");
            if (newestFirst && wantsNative && type == "token_usage_record" &&
                TurnAccounting.ReadSessionRecord(payload, _sessionId) is { } nativeSession)
            {
                _coldSessionRecord ??= nativeSession;
                if (wantsNativeBaseline) coldTurns!.ObserveNativeBaseline(lineStart);
            }
            if (wantsNatural && TurnAccounting.Read(type, payload, _sessionId) is { } observation)
            {
                if (coldTurns is not null) coldTurns.Observe(observation, lineStart);
                else _turnAccounting.Observe(observation);
            }
            if (accountingOnly) return;
            if (wantsModel && type == "turn_context" && StringProperty(payload, "model") is { Length: > 0 and <= 100 } model)
                _model = model;
            if (type != "event_msg") return;
            switch (StringProperty(payload, "type"))
            {
                case "token_count" when wantsToken && IsFromSession(payload):
                    var usage = FromTokenCount(payload, out var observedRequest);
                    if (usage is not null && (!newestFirst || _usage is null)) _usage = usage;
                    if (allowActivity && (!newestFirst || !_recentRequest.Seen) && observedRequest.Seen)
                        _recentRequest = observedRequest;
                    break;
                case "task_complete" when wantsTurn && IsFromSession(payload) && ReadCompletion(payload) is { } completion:
                    if (completedNewestFirst is not null) completedNewestFirst.Add(completion);
                    else RememberCompletion(completion);
                    break;
                case "item_completed" when wantsTiming &&
                    Guid.TryParseExact(StringProperty(payload, "thread_id"), "D", out Guid timingSession) &&
                    timingSession == _sessionId && ObjectProperty(payload, "item") is { } item:
                    RecordToolCompletion(item, newestFirst);
                    break;
            }
        }
        catch (JsonException)
        {
            // Bad records are isolated; an incomplete final line is only parsed after its LF is written.
        }
    }

    // Legacy token and turn completion events do not include thread_id. The verified rollout binds them.
    private bool IsFromSession(JsonElement payload) =>
        !payload.TryGetProperty("thread_id", out var id) || id.ValueKind == JsonValueKind.Null ||
        (id.ValueKind == JsonValueKind.String && Guid.TryParseExact(id.GetString(), "D", out Guid eventSession) &&
            eventSession == _sessionId);

    private static TurnCompletion? ReadCompletion(JsonElement payload)
    {
        if (StringProperty(payload, "turn_id") is not { Length: > 0 and <= 128 } id || string.IsNullOrWhiteSpace(id)) return null;
        TimeSpan? duration = ReadMilliseconds(payload, "duration_ms");
        TimeSpan? firstToken = ReadMilliseconds(payload, "time_to_first_token_ms");
        if (duration is not null && firstToken > duration) firstToken = null;
        long? completedAt = NonnegativeInteger(payload, "completed_at");
        DateTimeOffset? timestamp = completedAt is long seconds && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
        return new(id, duration, firstToken, timestamp);
    }

    private void RememberCompletion(TurnCompletion turn)
    {
        if (_completedIds.Contains(turn.Id)) return;
        // A complete event includes its original completion time. An old replay can outlive the ID cache.
        if (turn.CompletedAt is DateTimeOffset timestamp)
        {
            if (timestamp < _latestCompletionTimestamp) return;
            _latestCompletionTimestamp = timestamp;
        }
        _completedIds.Add(turn.Id);
        _completionOrder.Enqueue(turn.Id);
        if (_completionOrder.Count > RecentCompletionLimit) _completedIds.Remove(_completionOrder.Dequeue());
        _completedTurn = turn;
    }

    private static TimeSpan? ReadMilliseconds(JsonElement payload, string key) =>
        NonnegativeInteger(payload, key) is long ms && ms <= long.MaxValue / TimeSpan.TicksPerMillisecond
            ? TimeSpan.FromTicks(ms * TimeSpan.TicksPerMillisecond) : null;

    private void RecordToolCompletion(JsonElement item, bool newestFirst)
    {
        switch (StringProperty(item, "type"))
        {
            case "CommandExecution" when !newestFirst || !_commandDuration.Seen:
                _commandDuration = (true, ReadDuration(item));
                break;
            case "McpToolCall" when !newestFirst || !_mcpDuration.Seen:
                _mcpDuration = (true, ReadDuration(item));
                break;
        }
    }

    // Rust Duration is persisted as { secs, nanos }. Use its elapsed value rather than event timestamps.
    private static TimeSpan? ReadDuration(JsonElement item)
    {
        if (ObjectProperty(item, "duration") is not { } duration ||
            !duration.TryGetProperty("secs", out var secondsValue) || secondsValue.ValueKind != JsonValueKind.Number ||
            !secondsValue.TryGetInt64(out long seconds) || seconds < 0 ||
            !duration.TryGetProperty("nanos", out var nanosValue) || nanosValue.ValueKind != JsonValueKind.Number ||
            !nanosValue.TryGetInt32(out int nanos) || nanos is < 0 or >= 1_000_000_000)
            return null;

        long fraction = nanos / 100; // One TimeSpan tick is 100 ns.
        return seconds <= (long.MaxValue - fraction) / TimeSpan.TicksPerSecond
            ? TimeSpan.FromTicks(seconds * TimeSpan.TicksPerSecond + fraction)
            : null;
    }

    private bool CheckpointMatches(FileStream stream, long length)
    {
        if (length < _offset) return false;
        int count = (int)Math.Min(CheckpointBytes, _offset);
        Span<byte> current = stackalloc byte[count];
        stream.Position = _offset - count;
        stream.ReadExactly(current);
        return current.SequenceEqual(_checkpoint.AsSpan(0, count));
    }

    private void SaveCheckpoint(FileStream stream)
    {
        int count = (int)Math.Min(CheckpointBytes, _offset);
        stream.Position = _offset - count;
        stream.ReadExactly(_checkpoint.AsSpan(0, count));
    }

    private void Reset()
    {
        _identity = null;
        _packed = null;
        FoundVerifiedRollout = false;
        _offset = 0;
        _usage = null;
        _published = null;
        _coldSessionRecord = null;
        _turnAccounting.Reset(forked: false);
        _model = null;
        _commandDuration = default;
        _mcpDuration = default;
        _recentRequest = default;
        _completedTurn = null;
        _latestCompletionTimestamp = null;
        _completedIds.Clear();
        _completionOrder.Clear();
        _partialLine.SetLength(0);
        _discardPartial = false;
    }

    private sealed record TurnCompletion(string Id, TimeSpan? Duration, TimeSpan? TimeToFirstToken,
        DateTimeOffset? CompletedAt);
}
