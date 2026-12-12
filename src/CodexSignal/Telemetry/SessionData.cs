namespace CodexSignal.Telemetry;

// Binding and reads are serialized by the caller. A snapshot can survive a failed refresh only for its confirmed ID.
internal sealed class SessionData(string sessionsRoot, bool includeAttached = true)
{
    // Reuse parsing work for the two most recently visited threads. A cursor never
    // authorizes display: every visit reopens the indexed file and checks its ledger.
    private sealed record Cursor(Guid Id, RolloutMonitor Monitor, AttachedUsage? Children);
    private Cursor? _active, _previous;
    private Guid? _currentId;
    private TokenSnapshot? _lastValid;

    public bool IsRetained { get; private set; }

    public TokenSnapshot? Read(Guid? id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (id == Guid.Empty) id = null;
        if (_currentId != id)
        {
            _currentId = id;
            _lastValid = null;
        }

        if (id is not Guid root)
        {
            IsRetained = false;
            return null;
        }
        if (_active?.Id != root)
        {
            var next = _previous?.Id == root ? _previous :
                new Cursor(root, new RolloutMonitor(sessionsRoot), includeAttached ? new AttachedUsage(sessionsRoot) : null);
            _previous = _active;
            _active = next;
        }

        var fresh = _active.Monitor.Read(root, cancellationToken);
        if (fresh is not null && _active.Children is { } attachedUsage)
        {
            var linked = attachedUsage.Read(root, fresh.CurrentTurn?.RootId, fresh.PreviousTurn?.RootId, cancellationToken);
            fresh = Combine(fresh, linked);
        }
        // A verified replacement may simply contain no usable telemetry yet.
        if (_active.Monitor.FoundVerifiedRollout) _lastValid = fresh;
        IsRetained = fresh is null && _lastValid is not null;
        return _lastValid;
    }

    // Always combine with the direct thread snapshot, including when only a child has new usage.
    internal static TokenSnapshot Combine(TokenSnapshot direct, AttachedUsageResult attached)
    {
        if (!attached.Verified) return direct with { Delegated = DelegatedCoverage.MainThreadOnly };
        if (attached.ThreadCount == 0 || attached.Session is null) return direct;
        try
        {
            var session = Sum(direct.SessionUsage, attached.Session);
            return direct with
            {
                InputTokens = session.InputTokens,
                OutputTokens = session.OutputTokens,
                TotalTokens = session.TotalTokens,
                CachedInputTokens = session.CachedInputTokens,
                ReasoningTokens = session.ReasoningTokens,
                CurrentTurn = CombineTurn(direct.CurrentTurn, attached.CurrentTurn),
                PreviousTurn = CombineTurn(direct.PreviousTurn, attached.PreviousTurn),
                Delegated = DelegatedCoverage.Included
            };
        }
        catch (OverflowException) { return direct with { Delegated = DelegatedCoverage.MainThreadOnly }; }
    }

    private static TurnUsageSnapshot? CombineTurn(TurnUsageSnapshot? turn, TokenUsageBreakdown? extra) =>
        turn?.Usage is { } own && extra is not null ? turn with { Usage = Sum(own, extra) } : turn;

    private static TokenUsageBreakdown Sum(TokenUsageBreakdown a, TokenUsageBreakdown b) => checked(new(
        a.InputTokens + b.InputTokens, a.OutputTokens + b.OutputTokens, a.TotalTokens + b.TotalTokens,
        a.CachedInputTokens + b.CachedInputTokens, a.ReasoningTokens + b.ReasoningTokens));
}
