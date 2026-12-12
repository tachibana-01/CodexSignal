using System.Buffers;
using System.IO;
using System.Text.Json;
using ZstdSharp;

namespace CodexSignal.Telemetry;

internal sealed record AttachedUsageResult(bool Verified, int ThreadCount, TokenUsageBreakdown? Session,
    TokenUsageBreakdown? CurrentTurn, TokenUsageBreakdown? PreviousTurn);

// A selected root owns this cache. SQLite supplies membership, while each child's own response
// receipts supply usage. A thread ledger is a continuity check, never an additive contribution.
internal sealed class AttachedUsage(string sessionsRoot)
{
    private static readonly TokenUsageBreakdown Zero = new(0, 0, 0, 0, 0);
    private readonly RolloutStore _store = new(sessionsRoot);
    private readonly Dictionary<Guid, Ledger> _ledgers = [];
    private Guid _root;
    private AttachedUsageResult? _last;
    private (string?, string?) _lastScopes;

    internal AttachedUsageResult Read(Guid sessionId, string? currentTurnId, string? previousTurnId,
        CancellationToken cancellationToken = default)
    {
        int count = 0;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_root != sessionId)
            {
                _ledgers.Clear();
                _last = null;
                _root = sessionId;
            }
            var children = ReadIndex(_store.Database, sessionId);
            count = children.Count;
            // A missing edge may reflect an incomplete or replaced index. Never silently reduce live totals.
            if (_ledgers.Keys.Except(children.Keys).Any()) return Unavailable(count);
            foreach (var (id, edge) in children)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_ledgers.TryGetValue(id, out var ledger) || ledger.Edge != edge)
                {
                    ledger = new Ledger(edge);
                    _ledgers[id] = ledger;
                    _last = null;
                }
                using var stream = _store.Open(edge.Path);
                if (ledger.Refresh(stream, sessionId, cancellationToken)) _last = null;
                if (!ledger.Valid) return Unavailable(count);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (_last is not null && _lastScopes == (currentTurnId, previousTurnId)) return _last;
            TokenUsageBreakdown session = Zero, current = Zero, previous = Zero;
            var responseIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ledger in _ledgers.Values)
            {
                foreach (var (response, receipt) in ledger.Receipts)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!responseIds.Add(response)) return Unavailable(count);
                    session = Sum(session, receipt.Raw);
                    if (receipt.RootTurn == currentTurnId) current = Sum(current, receipt.Raw);
                    if (receipt.RootTurn == previousTurnId) previous = Sum(previous, receipt.Raw);
                }
            }
            _lastScopes = (currentTurnId, previousTurnId);
            return _last = new(true, count, session, currentTurnId is null ? null : current, previousTurnId is null ? null : previous);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or OverflowException or JsonException or DllNotFoundException or EntryPointNotFoundException)
        {
            return Unavailable(count);
        }
    }

    private AttachedUsageResult Unavailable(int count)
    {
        _last = null;
        return new(false, count, null, null, null);
    }

    private static TokenUsageBreakdown Sum(TokenUsageBreakdown a, TokenUsageBreakdown b)
    {
        checked
        {
            return new(a.InputTokens + b.InputTokens, a.OutputTokens + b.OutputTokens, a.TotalTokens + b.TotalTokens,
                a.CachedInputTokens + b.CachedInputTokens, a.ReasoningTokens + b.ReasoningTokens);
        }
    }

    private sealed record Edge(Guid Id, Guid Parent, string Path);
    private sealed record Receipt(string RootTurn, string Turn, TokenUsageBreakdown Raw, TokenUsageBreakdown ThreadTotal);

    private sealed class Ledger(Edge edge)
    {
        private const int LineLimit = 1024 * 1024;
        private const int BlockBytes = 64 * 1024;
        private const int PrefixBytes = 256;
        // A child scan has no temporary file or disk-space limit. Reject pathological expansions
        // above 16 GiB per child rather than accepting a partial contribution.
        private const long MaxExpandedBytes = 16L * 1024 * 1024 * 1024;
        internal Edge Edge { get; } = edge;
        internal Dictionary<string, Receipt> Receipts { get; } = new(StringComparer.Ordinal);
        internal bool Valid => _header && !_broken && (Receipts.Count > 0 || !_legacyUsageSeen);

        private bool _header, _broken, _oversize, _legacyUsageSeen;
        private long _offset;
        private (uint Volume, uint High, uint Low) _file;
        private long _lastWrite;
        private RolloutRevision? _packed;
        private readonly byte[] _checkpoint = new byte[128];
        private byte[] _partial = [];
        private TokenUsageBreakdown _sum = Zero;

        internal bool Refresh(FileStream source, Guid root, CancellationToken cancellationToken)
        {
            var revision = RolloutRevision.Read(source);
            if (CompressedRollout.IsCompressed(source))
            {
                if (_packed == revision) return false;
                Reset();
                try
                {
                    // Child receipts are read strictly in order. Drain and validate the entire
                    // frame before committing a revision, even when a receipt was seen early.
                    using var decoder = new DecompressionStream(source, bufferSize: BlockBytes,
                        checkEndOfStream: true, leaveOpen: true);
                    Scan(decoder, root, null, cancellationToken);
                }
                catch (Exception error) when (error is ZstdException or InvalidDataException or EndOfStreamException)
                {
                    _broken = true;
                    Receipts.Clear();
                }
                if (RolloutRevision.Read(source) != revision) throw new IOException();
                _packed = revision;
                return true;
            }

            bool reset = _packed.HasValue || revision.File != _file || revision.Length < _offset ||
                (revision.Length == _offset && revision.Written != _lastWrite) || !MatchesCheckpoint(source);
            if (reset) Reset();
            if (_offset == revision.Length) return reset;
            int before = Receipts.Count;
            // A cancellation or failed read must never commit a partially advanced cursor.
            _file = default;
            source.Position = _offset;
            Scan(source, root, revision.Length, cancellationToken);
            int checkpoint = (int)Math.Min(_offset, _checkpoint.Length);
            source.Position = _offset - checkpoint;
            source.ReadExactly(_checkpoint.AsSpan(0, checkpoint));
            _file = revision.File;
            _lastWrite = revision.Written;
            return reset || before != Receipts.Count;
        }

        private void Reset()
        {
            _file = default;
            _packed = null;
            _header = _broken = _oversize = _legacyUsageSeen = false;
            _offset = 0;
            _partial = [];
            _sum = Zero;
            Receipts.Clear();
        }

        private void Scan(Stream stream, Guid root, long? end, CancellationToken cancellationToken)
        {
            // Keep only an unfinished ordinary record between refreshes. A large model input
            // should not leave a megabyte-scale MemoryStream behind for every child thread.
            byte[] bytes = ArrayPool<byte>.Shared.Rent(LineLimit + BlockBytes);
            try
            {
                int pending = _partial.Length;
                _partial.CopyTo(bytes, 0);
                while (end is null || _offset < end)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int limit = end is long length ? (int)Math.Min(BlockBytes, length - _offset) : BlockBytes;
                    int count = stream.Read(bytes, pending, limit);
                    if (count == 0)
                    {
                        if (end.HasValue) throw new EndOfStreamException();
                        break;
                    }
                    _offset += count;
                    if (end is null && _offset > MaxExpandedBytes) throw new InvalidDataException();
                    int start = 0, search = pending;
                    int total = pending + count;
                    int lf;
                    while ((lf = Array.IndexOf(bytes, (byte)'\n', search, total - search)) >= 0)
                    {
                        ParseLine(root, bytes.AsMemory(start, lf - start));
                        _oversize = false;
                        start = search = lf + 1;
                    }
                    pending = total - start;
                    // Keep the prefix used to distinguish unrelated oversized items from
                    // oversized receipts. Reject the latter only once the LF commits them.
                    _oversize |= pending > LineLimit;
                    if (_oversize) pending = PrefixBytes;
                    if (start != 0) bytes.AsSpan(start, pending).CopyTo(bytes);
                }
                _partial = end.HasValue ? bytes.AsSpan(0, pending).ToArray() : [];
            }
            finally { ArrayPool<byte>.Shared.Return(bytes); }
        }

        private bool MatchesCheckpoint(FileStream stream)
        {
            int count = (int)Math.Min(_offset, _checkpoint.Length);
            if (count == 0) return true;
            Span<byte> bytes = stackalloc byte[128];
            stream.Position = _offset - count;
            stream.ReadExactly(bytes[..count]);
            return bytes[..count].SequenceEqual(_checkpoint.AsSpan(0, count));
        }

        private void ParseLine(Guid root, ReadOnlyMemory<byte> data)
        {
            if (_broken) return;
            var prefix = data.Span[..Math.Min(PrefixBytes, data.Length)];
            if (_header && prefix.IndexOf("\"token_usage_record\""u8) < 0 &&
                (Receipts.Count > 0 || prefix.IndexOf("\"token_count\""u8) < 0)) return;
            if (_oversize || data.Length > LineLimit) { _broken = true; return; }
            try
            {
                using var json = JsonDocument.Parse(data);
                var row = json.RootElement;
                if (TokenSnapshot.ObjectProperty(row, "payload") is not { } payload) { _broken = true; return; }
                if (!_header)
                {
                    _header = TokenSnapshot.StringProperty(row, "type") == "session_meta" &&
                        Id(payload, "id") == Edge.Id && Id(payload, "session_id") == root &&
                        Id(payload, "parent_thread_id") == Edge.Parent &&
                        TokenSnapshot.ObjectProperty(payload, "source") is { } source &&
                        TokenSnapshot.ObjectProperty(source, "subagent") is { } agent &&
                        TokenSnapshot.ObjectProperty(agent, "thread_spawn") is { } spawn && Id(spawn, "parent_thread_id") == Edge.Parent;
                    _broken = !_header;
                    return;
                }
                string? type = TokenSnapshot.StringProperty(row, "type");
                if (type == "event_msg" && TokenSnapshot.StringProperty(payload, "type") == "token_count" &&
                    TokenSnapshot.ObjectProperty(payload, "info") is not null &&
                    (!payload.TryGetProperty("thread_id", out var legacyOwner) || legacyOwner.ValueKind == JsonValueKind.Null ||
                        Id(payload, "thread_id") == Edge.Id))
                    _legacyUsageSeen = true;
                if (type != "token_usage_record") return;
                Guid? owner = Id(payload, "thread_id");
                if (owner is null) { _broken = true; return; }
                if (owner != Edge.Id) return; // A fork can contain the parent's receipts.
                if (Id(payload, "session_id") != root || Key(payload, "root_turn_id") is not { } turn ||
                    Key(payload, "turn_id") is not { } localTurn || Key(payload, "response_id") is not { } response ||
                    Usage(payload, "usage") is not { } raw || Usage(payload, "thread_token_usage") is not { } thread)
                {
                    _broken = true;
                    return;
                }
                var receipt = new Receipt(turn, localTurn, raw, thread);
                if (Receipts.TryGetValue(response, out var prior))
                {
                    _broken = prior != receipt;
                    return;
                }
                _sum = Sum(_sum, raw);
                // Missing old responses, counter rollback, or inherited non-zero baseline cannot prove a complete total.
                if (_sum != thread) { _broken = true; return; }
                Receipts.Add(response, receipt);
            }
            catch (JsonException) { _broken = true; }
        }

        private static Guid? Id(JsonElement value, string key) =>
            Guid.TryParseExact(TokenSnapshot.StringProperty(value, key), "D", out var id) ? id : null;

        private static string? Key(JsonElement value, string key) =>
            TokenSnapshot.StringProperty(value, key) is { Length: > 0 and <= 256 } text && !string.IsNullOrWhiteSpace(text) ? text : null;

        private static TokenUsageBreakdown? Usage(JsonElement payload, string key)
        {
            if (TokenSnapshot.ObjectProperty(payload, key) is not { } value) return null;
            var raw = TokenUsageBreakdown.Read(value);
            return raw.InputTokens is long input && raw.OutputTokens is long output &&
                raw.TotalTokens is long total && input <= total && output == total - input &&
                TokenUsageBreakdown.ValidCache(raw.CachedInputTokens, input) == raw.CachedInputTokens &&
                TokenUsageBreakdown.ValidReasoning(raw.ReasoningTokens, output) == raw.ReasoningTokens ? raw : null;
        }
    }

    private const string FamilySql = """
        WITH RECURSIVE family(parent,id) AS (
            SELECT NULL, ?1 UNION
            SELECT edge.parent_thread_id, edge.child_thread_id FROM thread_spawn_edges edge
            JOIN family ON family.id=edge.parent_thread_id
        )
        SELECT parent, family.id, threads.rollout_path FROM family
        LEFT JOIN threads ON threads.id=family.id LIMIT 4098
        """;

    private static Dictionary<Guid, Edge> ReadIndex(string path, Guid root)
    {
        // Open existing database read-only. A left join keeps missing descendant metadata visible as an error.
        var edges = new Dictionary<Guid, Edge>();
        bool foundRoot = false;
        ThreadIndex.Query(path, FamilySql, root, row =>
        {
            if (!Guid.TryParseExact(ThreadIndex.Column(row, 1), "D", out Guid id) ||
                ThreadIndex.Column(row, 2) is not { Length: > 0 } file) throw new InvalidDataException();
            if (ThreadIndex.Column(row, 0) is not { } parent)
            {
                if (id != root || foundRoot) throw new InvalidDataException();
                foundRoot = true;
            }
            else if (!Guid.TryParseExact(parent, "D", out Guid parentId) || id == root ||
                edges.Count >= 4096 || !edges.TryAdd(id, new(id, parentId, file))) throw new InvalidDataException();
        });
        if (!foundRoot) throw new InvalidDataException();
        return edges;
    }
}
