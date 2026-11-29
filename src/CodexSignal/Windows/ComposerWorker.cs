using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace CodexSignal.Windows;

// UIA registration and removal must run on the same non-UI thread.
internal sealed class ComposerWorker : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private AutomationElement? _document, _composer;
    private AutomationPropertyChangedEventHandler? _titleChanged, _boundsChanged;
    private StructureChangedEventHandler? _structureChanged;
    private int _subscription;

    internal ComposerWorker()
    {
        var thread = new Thread(Run) { IsBackground = true, Name = "CodexSignal UI Automation" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    internal Task<T> Read<T>(Func<T> callback)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            try { completion.SetResult(callback()); }
            catch (Exception error) { completion.SetException(error); }
        });
        return completion.Task;
    }

    internal (bool Title, bool Geometry) Watch(ComposerTarget? target,
        Action<nint> geometryInvalidated, Action<nint> selectionInvalidated)
    {
        if (target is null)
        {
            Unwatch();
            return default;
        }

        if (!SameElement(_document, target.Document) || !SameElement(_composer, target.Composer))
        {
            Unwatch();
            _document = target.Document;
            _composer = target.Composer;
        }

        int subscription = Volatile.Read(ref _subscription);
        void Changed(Action<nint> invalidated)
        {
            if (Volatile.Read(ref _subscription) == subscription) invalidated(target.Window.Handle);
        }

        if (_titleChanged is null && _document is { } document)
        {
            AutomationPropertyChangedEventHandler title = (_, _) => Changed(selectionInvalidated);
            try
            {
                Automation.AddAutomationPropertyChangedEventHandler(document, TreeScope.Element, title, AutomationElement.NameProperty);
                _titleChanged = title;
            }
            catch (Exception error) when (IsProviderError(error)) { }
        }

        if (_boundsChanged is null)
        {
            AutomationPropertyChangedEventHandler bounds = (_, _) => Changed(geometryInvalidated);
            try
            {
                Automation.AddAutomationPropertyChangedEventHandler(target.Composer, TreeScope.Element | TreeScope.Children,
                    bounds, AutomationElement.BoundingRectangleProperty, AutomationElement.IsOffscreenProperty);
                _boundsChanged = bounds;
            }
            catch (Exception error) when (IsProviderError(error)) { }
        }
        if (_structureChanged is null)
        {
            StructureChangedEventHandler structure = (_, _) => Changed(geometryInvalidated);
            try
            {
                Automation.AddStructureChangedEventHandler(target.Composer, TreeScope.Element | TreeScope.Children, structure);
                _structureChanged = structure;
            }
            catch (Exception error) when (IsProviderError(error)) { }
        }
        return (_titleChanged is not null, _boundsChanged is not null && _structureChanged is not null);
    }

    public void Dispose() => _queue.CompleteAdding();

    private void Run()
    {
        foreach (Action callback in _queue.GetConsumingEnumerable()) callback();
        Unwatch();
    }

    private void Unwatch()
    {
        Interlocked.Increment(ref _subscription);
        if (_document is { } document && _titleChanged is { } title)
            IgnoreProviderError(() => Automation.RemoveAutomationPropertyChangedEventHandler(document, title));
        if (_composer is { } composer)
        {
            if (_boundsChanged is { } bounds)
                IgnoreProviderError(() => Automation.RemoveAutomationPropertyChangedEventHandler(composer, bounds));
            if (_structureChanged is { } structure)
                IgnoreProviderError(() => Automation.RemoveStructureChangedEventHandler(composer, structure));
        }
        _document = _composer = null;
        _titleChanged = _boundsChanged = null;
        _structureChanged = null;
    }

    private static void IgnoreProviderError(Action action)
    {
        try { action(); }
        catch (Exception error) when (IsProviderError(error)) { }
    }

    internal static bool SameElement(AutomationElement? first, AutomationElement? second)
    {
        if (first is null || second is null) return first is null && second is null;
        try { return first.Equals(second); }
        catch (Exception error) when (IsProviderError(error)) { return false; }
    }

    private static bool IsProviderError(Exception error) =>
        error is ElementNotAvailableException or InvalidOperationException or ArgumentException or COMException;
}
