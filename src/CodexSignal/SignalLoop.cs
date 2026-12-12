using System.IO;
using System.Security.Cryptography;
using System.Windows.Automation;
using System.Windows.Threading;
using CodexSignal.Preferences;
using CodexSignal.Selection;
using CodexSignal.Telemetry;
using CodexSignal.Windows;

namespace CodexSignal;

internal sealed class SignalLoop : IDisposable
{
    private const int RecoveryMilliseconds = 320;
    private const int UnavailableGraceMilliseconds = 2000;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly ComposerOverlay _overlay = new();
    internal event Action<UsageScope> ScopeRequested
    {
        add => _overlay.ScopeRequested += value;
        remove => _overlay.ScopeRequested -= value;
    }
    private readonly ComposerWorker _worker = new();
    private readonly ComposerWindowTracker _windows;
    private readonly SessionData _data;
    private readonly DesktopSelection _selection;
    private readonly RunDiagnostics _diagnostics;
    private ProductSettings _preferences;
    private Guid? _pinned;
    private WindowStamp? _observed;
    private ComposerTarget? _placement;
    private bool _canWatchSelection;
    private StripState _state;
    private bool _geometryPending, _disposed;
    private CancellationTokenSource? _pendingRead;
    // Accessed only by the serialized data worker. A new geometry sample forces a
    // fresh peer inventory, even when the selected document has not changed.
    private WindowSelectionScope? _peerScope;
    private long? _uncertainSince;
    private string? _partialReadReason;
    private long _nextGeometry, _nextData, _placementGeneration, _selectionGeneration, _geometryStartedAt;
    private long _geometryRevision, _acceptedGeometryRevision;
    private nint _queuedGeometryOwner;
    private long _displayedGeneration, _cacheGeneration = -1, _verifiedViewGeneration = -1;
    private string? _lastDiagnostic;
    private string _selectionEvidence = "AwaitingView";
    private bool _hadFocus;

    internal SignalLoop(string codexHome, ProductSettings preferences, RunDiagnostics diagnostics)
    {
        _windows = new ComposerWindowTracker(_worker);
        string sessions = Path.Combine(codexHome, "sessions");
        _data = new SessionData(sessions);
        _selection = new DesktopSelection(codexHome);
        _diagnostics = diagnostics;
        _preferences = preferences;
        _pinned = Pin(preferences);
        _state = Waiting(_pinned);
        _timer.Tick += OnTick;
    }

    internal void Start()
    {
        if (!_preferences.Enabled) return;
        _timer.Start();
        // The first host can attach before Application.Run installs the WPF context.
        _dispatcher.InvokeAsync(() => { if (_timer.IsEnabled) OnTick(this, EventArgs.Empty); });
    }

    internal void ApplySettings(ProductSettings updated)
    {
        bool wasEnabled = _preferences.Enabled;
        _preferences = updated;
        Guid? pinned = Pin(updated);
        if (_pinned != pinned)
        {
            _pinned = pinned;
            ClearSelection();
            _nextGeometry = 0;
        }
        if (wasEnabled != updated.Enabled)
        {
            Relocate();
            _timer.IsEnabled = updated.Enabled;
            if (!updated.Enabled) ReportHidden("Disabled");
        }
        else Present();
    }

    internal void Relocate()
    {
        _windows.InvalidateSearch();
        ForgetPlacement();
        _observed = null;
        ReportHidden("RelocateRequested");
    }

    public void Dispose()
    {
        _disposed = true;
        _pendingRead?.Cancel();
        Volatile.Write(ref _observed, null);
        _windows.InvalidateSearch();
        _timer.Stop();
        _timer.Tick -= OnTick;
        _overlay.Dispose();
        _worker.Dispose();
    }

    private void OnTick(object? sender, EventArgs args)
    {
        if (!_preferences.Enabled)
        {
            ReportHidden("Disabled");
            return;
        }
        long now = Environment.TickCount64;
        nint foreground = Native.GetForegroundWindow();
        WindowStamp? current = _windows.Read(foreground, now);
        bool active = current is not null && foreground == current.Handle;
        if (current != _observed)
        {
            if (current is not null && _observed is { } old &&
                current.Handle == old.Handle && current.ProcessId == old.ProcessId && _placement is not null)
            {
                // Bounds or DPI changed on the same host. Keep the data and HWND pending a fresh row.
                _placementGeneration++;
                _overlay.WithholdDrawing("WindowBoundsChanged");
                _verifiedViewGeneration = -1;
                _nextGeometry = 0;
            }
            else ForgetPlacement();
            _observed = current;
            ReportHidden("OwnerOrBoundsChanged");
        }
        if (_hadFocus != active)
        {
            _hadFocus = active;
            Interlocked.Increment(ref _geometryRevision);
            _overlay.SuspendInteraction();
            _nextGeometry = 0;
        }
        _overlay.Pulse();
        if (current is null) return;

        long startedAt = Volatile.Read(ref _geometryStartedAt);
        if (_geometryPending && startedAt > 0 && now - startedAt >= 5000 && _uncertainSince is null)
            AwaitGeometry("UnresponsiveGeometryRead");
        if (MustWithhold(now) && _overlay.IsVisible)
            _overlay.WithholdDrawing("AwaitingFreshAnchorProof");

        bool prompt = !_geometryPending && active && now - startedAt >= RecoveryMilliseconds && _overlay.NeedsPromptGeometry;
        if (!_geometryPending && (now >= _nextGeometry || prompt))
        {
            Volatile.Write(ref _geometryStartedAt, 0); // queued discovery work has not queried this row
            _nextGeometry = now + (active ? RecoveryMilliseconds : 800);
            _ = UpdateGeometry(current);
        }
        RefreshIfDue(current, now);
        if (_placement is not null) ReportVisible();
    }

    private void RefreshIfDue(WindowStamp current, long now)
    {
        if (_placement is { } target && target.Window == current && _pendingRead is null && now >= _nextData &&
            _verifiedViewGeneration == Volatile.Read(ref _selectionGeneration))
        {
            _nextData = now + (_hadFocus ? 350 : 1000);
            _ = UpdateData(target);
        }
    }

    private async Task UpdateGeometry(WindowStamp current)
    {
        _geometryPending = true;
        long generation = _placementGeneration;
        long revision = Volatile.Read(ref _geometryRevision);

        long viewGeneration = Volatile.Read(ref _selectionGeneration);
        ComposerTarget? accepted = _placement;
        ComposerTarget? previous = accepted?.Window == current ? accepted : null;
        var discovery = _windows.TakeDiscovery(current);
        var painted = _overlay.PaintedBounds;
        try
        {
            var sample = await _worker.Read(() =>
            {
                Volatile.Write(ref _geometryStartedAt, Environment.TickCount64);
                ComposerProbe probe = discovery is not null && ComposerLocator.StillMatchesDiscovery(discovery) &&
                    Environment.TickCount64 - discovery.SampledAt < RecoveryMilliseconds
                    ? new(discovery, null) : ComposerLocator.Read(current);
                bool local = previous is not null && probe.Incomplete;
                long measuredRevision = revision;
                if (local)
                    probe = ComposerLocator.TryRevalidatePlacement(previous!, painted);
                else if (probe.Target is { } found && revision != Volatile.Read(ref _geometryRevision))
                {
                    measuredRevision = Volatile.Read(ref _geometryRevision);
                    probe = ComposerLocator.TryRevalidatePlacement(found);
                    local = true;
                }
                // Watch may have attached to a newer renderer during a discarded read.
                // Only the document that supplied the displayed data establishes continuity.
                bool sameDocument = accepted?.Document is { } document &&
                    ComposerWorker.SameElement(document, probe.Target?.Document);
                if (local && sameDocument && previous?.IsBlankComposer == true &&
                    previous.WindowTitle == probe.Target?.WindowTitle)
                    probe = probe with { Target = probe.Target! with { IsBlankComposer = true } };
                long measuredAt = Environment.TickCount64;
                (bool Title, bool Geometry)? watches = !local && !probe.Incomplete
                    ? _worker.Watch(probe.Target, GeometryInvalidated, SelectionInvalidated) : null;
                return (probe, sameDocument, watches, measuredAt, measuredRevision);
            });
            if (_disposed || !_preferences.Enabled || generation != _placementGeneration ||
                _observed != current || !current.IsCurrent()) return;

            if (sample.probe.Target is not { } target)
            {
                if (sample.probe.Incomplete) AwaitGeometry(sample.probe.Reason);
                else
                {
                    if (sample.probe.Reason == "ChatOnlyView") _windows.LeaveChatOnlyWindow(current);
                    if (_placement is not null) ForgetPlacement();
                    ReportHidden($"NoSafeComposerGap cause={sample.probe.Reason}");
                }
                return;
            }
            if (Environment.TickCount64 - sample.measuredAt >= UnavailableGraceMilliseconds)
            {
                AwaitGeometry("SampleExpiredBeforeDelivery");
                return;
            }

            AcceptView(target, viewGeneration, sample.sameDocument, sample.watches);
            _acceptedGeometryRevision = sample.measuredRevision;
            if (_acceptedGeometryRevision == Volatile.Read(ref _geometryRevision))
            {
                _uncertainSince = null;
                _partialReadReason = sample.watches is null ? "AttachedAnchorsVerified" : null;
            }
            // Subscription coverage allows a quiet row to wait for changes. A full audit
            // still discovers document replacements and obstructions outside that subtree.
            // Preserve an invalidation received after the sample, including a title event.
            if (_nextGeometry != 0 && sample.watches is { Geometry: true } &&
                _acceptedGeometryRevision == Volatile.Read(ref _geometryRevision))
                _nextGeometry = sample.measuredAt + (_hadFocus ? 1800 : 3000);
            Present();
            RefreshIfDue(current, Environment.TickCount64);
        }
        catch (Exception error) when (IsLocalFailure(error))
        {
            if (!_disposed && generation == _placementGeneration) AwaitGeometry($"Geometry{error.GetType().Name}");
        }
        finally { _geometryPending = false; }
    }

    private bool MustWithhold(long now) =>
        _uncertainSince is long first && now - first >= UnavailableGraceMilliseconds;

    private void AcceptView(ComposerTarget target, long generation, bool sameDocument, (bool Title, bool Geometry)? watches)
    {
        bool changed = !sameDocument || !SameView(_placement, target);
        if (watches is { } installed)
        {
            changed |= _canWatchSelection != installed.Title;
            _canWatchSelection = installed.Title;
        }
        if (changed && _pinned is null)
        {
            long invalidated = ClearSelection();
            if (invalidated == generation + 1) generation = invalidated;
            _verifiedViewGeneration = -1;
        }
        // Only a full read establishes a generation. A check of the same row
        // leaves the independent route and live-document checks running.
        if (watches.HasValue) _verifiedViewGeneration = generation;
        _placement = target;
    }

    private void AwaitGeometry(string? reason)
    {
        _uncertainSince ??= Environment.TickCount64;
        _partialReadReason = reason;
        _overlay.SuspendInteraction();
        if (_placement is null) ReportHidden($"AwaitingGeometry cause={reason}");
    }

    private async Task UpdateData(ComposerTarget target)
    {
        using var read = new CancellationTokenSource();
        _pendingRead = read;
        long generation = Volatile.Read(ref _selectionGeneration);
        Guid? pinned = _pinned;
        Guid? previouslyConfirmed = _displayedGeneration == generation && _state.Mode == BindingMode.Automatic
            ? _state.SessionId : null;
        bool canWatchSelection = _canWatchSelection;
        try
        {
            var (result, evidence) = await Task.Run(() => ReadData(target, pinned, canWatchSelection, generation,
                previouslyConfirmed, read.Token), read.Token);
            if (!CanApplyData(target, generation)) return;
            bool displayChanged = _state != result;
            _state = result;
            _selectionEvidence = evidence;
            _displayedGeneration = generation;
            if (displayChanged) Present();
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (Exception error) when (IsLocalFailure(error))
        {
            if (CanApplyData(target, generation))
            {
                // SessionData already retains snapshots for a confirmed ID. A failure outside that
                // boundary may be in window identification, before an automatic ID was established.
                _state = pinned is not null && _state.SessionId == pinned && _state.Snapshot is not null
                    ? _state with { IsRetained = true } : Waiting(pinned);
                _selectionEvidence = "ReadInterrupted";
                Present();
                Record($"statistics=retry reason={error.GetType().Name}");
            }
        }
        finally { _pendingRead = null; }
    }

    private (StripState State, string Evidence) ReadData(ComposerTarget target, Guid? pinned, bool canWatchSelection,
        long generation, Guid? previouslyConfirmed, CancellationToken cancellationToken)
    {
        if (_cacheGeneration != generation)
        {
            _data.Read(null);
            _peerScope = null;
            _cacheGeneration = generation;
            previouslyConfirmed = null;
        }
        if (pinned is Guid fixedId)
        {
            var fixedSnapshot = _data.Read(fixedId, cancellationToken);
            return (new StripState(BindingMode.Pinned, fixedId, fixedSnapshot, false, _data.IsRetained), "Pinned");
        }
        if (!canWatchSelection) return Unidentified("TitleWatchUnavailable");

        // Collect already-attributed usage first. Only fresh window and route evidence below can
        // authorize displaying it. This puts the normal verification after potentially slow disk I/O.
        var snapshot = previouslyConfirmed is Guid priorId ? _data.Read(priorId, cancellationToken) : null;
        cancellationToken.ThrowIfCancellationRequested();
        var scope = ComposerLocator.ReadSelectionScope(target, _peerScope, cancellationToken);
        _peerScope = scope;
        cancellationToken.ThrowIfCancellationRequested();
        if (!scope.Verified) return Unidentified("WindowScopeUnverified");
        var selected = Resolve();
        if (selected.SessionId is null && !selected.IsConfirmedBlank) return Unidentified(_selection.LastReason);
        if (selected.IsConfirmedBlank || selected.SessionId != previouslyConfirmed)
        {
            snapshot = _data.Read(selected.SessionId, cancellationToken);
            if (selected.SessionId.HasValue)
            {
                // A cold first read can span a navigation, renderer replacement, or peer closure.
                cancellationToken.ThrowIfCancellationRequested();
                if (!ComposerLocator.StillShowsSelectionScope(target, scope)) return Unidentified("WindowScopeChanged");
                if (Resolve() != selected) return Unidentified("OwnerChangedDuringRead");
            }
        }
        if (!ComposerLocator.StillShowsChat(target)) return Unidentified("DocumentChanged");
        return (new StripState(BindingMode.Automatic, selected.SessionId, snapshot, selected.IsConfirmedBlank,
            _data.IsRetained), _selection.LastReason);

        DesktopSelectionResult Resolve() => _selection.ReadState(target.Window.ProcessId, target.WindowTitle,
            scope.ChatGptWindows, target.IsBlankComposer, scope.OtherWorkTitles);

        (StripState, string) Unidentified(string reason)
        {
            _data.Read(null);
            return (Waiting(null), reason);
        }
    }

    private bool CanApplyData(ComposerTarget target, long generation) =>
        !_disposed && _preferences.Enabled && SameView(_placement, target) &&
        _placement?.Window == target.Window && target.Window.IsCurrent() &&
        generation == Volatile.Read(ref _selectionGeneration) && _verifiedViewGeneration == generation;

    private void GeometryInvalidated(nint hwnd)
    {
        if (_dispatcher.HasShutdownStarted || Volatile.Read(ref _observed)?.Handle != hwnd) return;
        Interlocked.Increment(ref _geometryRevision);
        // Chromium may emit a burst of bounds and structure notifications for one
        // layout. One dispatcher callback can invalidate input for the latest revision.
        if (Interlocked.Exchange(ref _queuedGeometryOwner, hwnd) != 0) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            var changedOwner = Interlocked.Exchange(ref _queuedGeometryOwner, 0);
            if (_disposed || _observed?.Handle != changedOwner) return;
            if (_acceptedGeometryRevision < Volatile.Read(ref _geometryRevision))
            {
                AwaitGeometry("LayoutChanged");
            }
            _nextGeometry = 0;
        }));
    }

    private void SelectionInvalidated(nint hwnd)
    {
        if (_dispatcher.HasShutdownStarted || Volatile.Read(ref _observed)?.Handle != hwnd) return;
        long generation = Interlocked.Increment(ref _selectionGeneration);
        Schedule(hwnd, () =>
        {
            if (_pinned is null && generation > _displayedGeneration)
            {
                _pendingRead?.Cancel();
                _state = Waiting(null);
                _selectionEvidence = "TitleChanged";
                Present();
            }
            _nextGeometry = _nextData = 0;
        });
    }

    private void Schedule(nint hwnd, Action action)
    {
        if (_dispatcher.HasShutdownStarted) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            if (!_disposed && _observed?.Handle == hwnd) action();
        }));
    }

    private void ForgetPlacement()
    {
        _placementGeneration++;
        _placement = null;
        _uncertainSince = null;
        _partialReadReason = null;
        _canWatchSelection = false;
        _nextGeometry = 0;
        ClearSelection();
        _overlay.Hide();
    }

    private long ClearSelection()
    {
        _pendingRead?.Cancel();
        long generation = Interlocked.Increment(ref _selectionGeneration);
        _state = Waiting(_pinned);
        _selectionEvidence = "AwaitingView";
        _nextData = 0;
        return generation;
    }

    private void Present()
    {
        if (!_preferences.Enabled || _placement is not { } target || target.Window != _observed ||
            MustWithhold(Environment.TickCount64)) return;
        if (!target.Window.IsCurrent())
        {
            _overlay.WithholdDrawing("WindowBoundsChanged");
            ReportHidden("OwnerOrBoundsChanged");
            return;
        }
        try
        {
            _overlay.Present(target, _state, _preferences,
                allowHit: target.InteractionVerified && _hadFocus && _uncertainSince is null &&
                    _acceptedGeometryRevision == Volatile.Read(ref _geometryRevision));
            ReportVisible();
        }
        catch (Exception error) when (IsLocalFailure(error))
        {
            _overlay.Hide();
            ReportHidden($"Render{error.GetType().Name}");
        }
    }

    private void ReportVisible()
    {
        bool visible = _overlay.IsVisible;
        _diagnostics.ObserveVisibility(visible, _overlay.SurfaceIssue ?? _partialReadReason ??
            (visible ? "PlacementVerified" : "SurfaceUnavailable"));
        if (!_diagnostics.Enabled)
        {
            _lastDiagnostic = null;
            return;
        }
        if (_placement is not { } target) return;
        string tag = _state.SessionId is Guid id ? Convert.ToHexString(SHA256.HashData(id.ToByteArray()))[..8] : "none";
        string snapshot = _state.Snapshot?.GetHashCode().ToString("X8") ?? "none";
        string statistics = _state.IsConfirmedBlank ? "initial" : _state.IsRetained ? "retained" :
            _state.Snapshot is not null ? "ready" : "unavailable";
        Record($"overlay={(visible ? "visible" : "hidden")} mode={_state.Mode} session={tag} evidence={_selectionEvidence} " +
            $"statistics={statistics} snapshot={snapshot} dpi={target.Window.Dpi} gap={target.Gap.Width:F0}x{target.Gap.Height:F0} " +
            $"geometry={(_uncertainSince.HasValue ? "pending" : "verified")} presentation={(_hadFocus ? "active" : "passive")}" +
            _overlay.Diagnostics + (_partialReadReason is not null ? " cause=" + _partialReadReason : ""));
    }

    private void ReportHidden(string reason)
    {
        _diagnostics.ObserveVisibility(false, reason);
        Record($"overlay=hidden reason={reason}");
    }

    private void Record(string message)
    {
        if (!_diagnostics.Enabled || message == _lastDiagnostic) return;
        _diagnostics.Write(message);
        _lastDiagnostic = message;
    }

    private static bool SameView(ComposerTarget? first, ComposerTarget second) =>
        first is not null && first.Window.Handle == second.Window.Handle &&
        first.WindowTitle == second.WindowTitle && first.IsBlankComposer == second.IsBlankComposer;

    private static Guid? Pin(ProductSettings settings) =>
        settings.PinnedLink is string link && RolloutMonitor.TryParseLocalLink(link, out Guid id) ? id : null;

    private static StripState Waiting(Guid? pinned) =>
        new(pinned is null ? BindingMode.Unidentified : BindingMode.Pinned, pinned, null);

    private static bool IsLocalFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or ElementNotAvailableException or
            System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception;
}
