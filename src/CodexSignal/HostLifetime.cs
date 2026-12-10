using System.Runtime.InteropServices;
using System.Windows.Threading;
using CodexSignal.Windows;

namespace CodexSignal;

// Owned by the UI dispatcher. Window events are scoped to the verified host process.
internal sealed class HostLifetime : IDisposable
{
    private const uint ObjectDestroy = 0x8001, ObjectHide = 0x8003;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Func<DesktopHost?> _find;
    private readonly Action _exit;
    private readonly Func<int, bool> _hasOpenWindow;
    private readonly WinEventProc _onWindowEvent;
    private DesktopHost? _host;
    private RegisteredWaitHandle? _wait;
    private nint _windowEvents;
    private bool _windowOpen, _windowCheckQueued, _exitRequested, _disposed;

    internal bool IsAttached => _host is not null;
    internal event Action<bool>? WindowChanged;

    internal HostLifetime(Func<DesktopHost?> find, Action exit, Func<int, bool>? hasOpenWindow = null)
    {
        _find = find;
        _exit = exit;
        _hasOpenWindow = hasOpenWindow ?? DesktopHost.HasOpenWindow;
        _onWindowEvent = WindowEvent;
    }

    internal bool TryAttach(DesktopHost? host = null)
    {
        if (_disposed || _exitRequested || _host is not null)
        {
            bool sameHost = !_disposed && !_exitRequested && _host is { HasExited: false } current &&
                (host is null || host.Id == current.Id);
            host?.Dispose();
            return sameHost;
        }
        host ??= _find();
        if (host is null) return false;
        if (host.HasExited)
        {
            host.Dispose();
            return false;
        }
        _host = host;
        _windowEvents = SetWinEventHook(ObjectDestroy, ObjectHide, 0, _onWindowEvent, (uint)host.Id, 0, 0);
        _wait = ThreadPool.RegisterWaitForSingleObject(host.Exited, (_, _) =>
        {
            if (!_dispatcher.HasShutdownStarted)
                _dispatcher.BeginInvoke(DispatcherPriority.Send, RequestExit);
        }, null, Timeout.Infinite, executeOnlyOnce: true);
        // When WinEvents are unavailable, retain the process-bound behavior.
        SetWindowOpen(_windowEvents == 0 || _hasOpenWindow(host.Id));
        return true;
    }

    private void WindowEvent(nint hook, uint kind, nint window, int objectId, int childId, uint thread, uint time)
    {
        if (window == 0 || objectId != 0 || childId != 0 || _windowCheckQueued || _exitRequested || _disposed) return;
        _windowCheckQueued = true;
        // Let queued window notifications settle before taking a fresh snapshot of the host.
        _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _windowCheckQueued = false;
            if (_disposed || _exitRequested || _host is null) return;
            SetWindowOpen(_hasOpenWindow(_host.Id));
        });
    }

    private void SetWindowOpen(bool open)
    {
        if (_windowOpen == open) return;
        _windowOpen = open;
        WindowChanged?.Invoke(open);
    }

    private void RequestExit()
    {
        if (_disposed || _exitRequested) return;
        _exitRequested = true;
        _exit();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_windowEvents != 0) UnhookWinEvent(_windowEvents);
        _wait?.Unregister(null);
        _host?.Dispose();
    }

    private delegate void WinEventProc(nint hook, uint kind, nint window, int objectId, int childId, uint thread, uint time);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint first, uint last, nint module, WinEventProc callback,
        uint process, uint thread, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hook);
}
