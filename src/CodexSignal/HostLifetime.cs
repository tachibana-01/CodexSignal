using System.Windows.Threading;
using CodexSignal.Windows;

namespace CodexSignal;

// Owned by the UI dispatcher. The Windows wait observes the exact process object
// that passed identity checks, including while all its windows are minimized.
internal sealed class HostLifetime : IDisposable
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Func<DesktopHost?> _find;
    private readonly Action<bool> _monitor;
    private readonly Action _exitIfReady;
    private readonly DispatcherTimer _restartGrace;
    private DesktopHost? _host;
    private RegisteredWaitHandle? _wait;
    private bool _initialized, _disposed;

    internal bool Enabled { get; private set; }
    internal bool ExitDue { get; private set; }

    internal HostLifetime(Func<DesktopHost?> find, Action<bool> monitor, Action exitIfReady, TimeSpan? grace = null)
    {
        _find = find;
        _monitor = monitor;
        _exitIfReady = exitIfReady;
        _restartGrace = new DispatcherTimer { Interval = grace ?? TimeSpan.FromSeconds(3) };
        _restartGrace.Tick += FinishHostExit;
    }

    internal void Configure(bool enabled, DesktopHost? launched = null)
    {
        if (_initialized && Enabled == enabled && launched is null) return;
        _initialized = true;
        Enabled = enabled;
        ExitDue = false;
        _restartGrace.Stop();
        if (enabled)
        {
            var host = launched ?? _find();
            if (host is not null) Attach(host);
            else
            {
                _monitor(false);
                ExitDue = true; // Manual launch opens settings and leaves when the user closes them.
            }
        }
        else
        {
            launched?.Dispose();
            ReleaseHost();
            _monitor(true);
        }
    }

    internal void Attach(DesktopHost host)
    {
        if (!Enabled || _disposed || _host is { HasExited: false })
        {
            host.Dispose();
            return;
        }
        if (host.HasExited)
        {
            host.Dispose();
            if (_host is null && !ExitDue) { _monitor(false); _restartGrace.Start(); }
            return;
        }
        // A new activation can reach the dispatcher before the old handle's wait callback.
        if (_host is not null) _monitor(false);
        ReleaseHost();
        _restartGrace.Stop();
        ExitDue = false;
        _host = host;
        _wait = ThreadPool.RegisterWaitForSingleObject(host.Exited, (_, _) =>
        {
            if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(() => HostExited(host));
        }, null, Timeout.Infinite, executeOnlyOnce: true);
        _monitor(true);
    }

    private void HostExited(DesktopHost ended)
    {
        if (_disposed || _host != ended) return;
        ReleaseHost();
        _monitor(false);
        _restartGrace.Start();
    }

    private void FinishHostExit(object? sender, EventArgs args)
    {
        _restartGrace.Stop();
        if (_disposed || !Enabled || _host is not null) return;
        var replacement = _find();
        if (replacement is not null && !replacement.HasExited)
        {
            Attach(replacement);
            return;
        }
        replacement?.Dispose();
        ExitDue = true;
        _exitIfReady();
    }

    private void ReleaseHost()
    {
        _wait?.Unregister(null);
        _wait = null;
        _host?.Dispose();
        _host = null;
    }

    public void Dispose()
    {
        _disposed = true;
        _restartGrace.Stop();
        _restartGrace.Tick -= FinishHostExit;
        ReleaseHost();
    }
}
