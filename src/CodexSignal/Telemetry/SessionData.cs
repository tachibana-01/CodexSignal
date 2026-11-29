namespace CodexSignal.Telemetry;

// Binding and reads are serialized by the caller. A snapshot can survive a failed refresh only for its confirmed ID.
internal sealed class SessionData(RolloutMonitor monitor, AttachedUsage? attachedUsage = null)
{
    private Guid? _currentId;
    private TokenSnapshot? _lastValid;

    public bool IsRetained { get; private set; }

    public TokenSnapshot? Read(Guid? id)
    {
        if (id == Guid.Empty) id = null;
        if (_currentId != id)
        {
            _currentId = id;
            _lastValid = null;
        }

        var fresh = id is Guid confirmed ? monitor.Read(confirmed) : null;
        if (fresh is not null && id is Guid root && attachedUsage is not null)
        {
            var linked = attachedUsage.Read(root, fresh.CurrentTurn?.RootId, fresh.PreviousTurn?.RootId);
            fresh = Combine(fresh, linked);
        }
        // A verified replacement may simply contain no usable telemetry yet.
        if (id is not null && monitor.FoundVerifiedRollout) _lastValid = fresh;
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
