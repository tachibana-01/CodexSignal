using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace CodexSignal.Windows;

// One strip follows one verified Work window. Changing keyboard focus alone does not change its owner.
internal sealed class ComposerWindowTracker(ComposerWorker worker)
{
    private WindowStamp? _followed;
    private ComposerTarget? _discovered;
    private nint _foreground;
    private long _revision, _nextSearch;
    private bool _searching;

    internal WindowStamp? Read(nint foreground, long now)
    {
        if (foreground != _foreground)
        {
            _foreground = foreground;
            InvalidateSearch();
        }
        if (_followed is { } previous &&
            (Native.GetWindowThreadProcessId(previous.Handle, out uint owner) == 0 || owner != previous.ProcessId))
        {
            _followed = null;
            InvalidateSearch();
        }

        // Remember a minimized or cloaked HWND. It can reappear while another app still has focus.
        var current = _followed is { } followed ? WindowStamp.ForWindow(followed.Handle) : null;
        if (!_searching && now >= _nextSearch && (_followed is null || foreground != _followed.Handle))
            _ = SearchAsync(foreground, _followed, _revision);
        return current;
    }

    internal void InvalidateSearch()
    {
        _revision++;
        _discovered = null;
        _nextSearch = 0;
    }

    // Discovery has already scanned the entire window. Hand that measurement to the
    // first placement only, never to a later resize, focus change or periodic audit.
    internal ComposerTarget? TakeDiscovery(WindowStamp owner)
    {
        var target = _discovered;
        _discovered = null;
        return target?.Window == owner ? target : null;
    }

    internal void LeaveChatOnlyWindow(WindowStamp window)
    {
        if (_followed?.Handle != window.Handle || _followed.ProcessId != window.ProcessId) return;
        _followed = null;
        InvalidateSearch();
    }

    private async Task SearchAsync(nint foreground, WindowStamp? followed, long revision)
    {
        _searching = true;
        try
        {
            var (candidate, retry) = await worker.Read(() => FindComposer(foreground, followed));
            if (revision != _revision || foreground != Native.GetForegroundWindow()) return;
            if (candidate is not null && candidate.Window.IsCurrent())
            {
                _followed = candidate.Window;
                _discovered = candidate;
            }
            _nextSearch = retry ? Environment.TickCount64 + 2000 : long.MaxValue;
        }
        catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or
            ArgumentException or COMException or Win32Exception or System.IO.IOException or UnauthorizedAccessException)
        {
            if (revision == _revision) _nextSearch = Environment.TickCount64 + 2000;
        }
        finally { _searching = false; }
    }

    private static (ComposerTarget? Candidate, bool Retry) FindComposer(nint foreground, WindowStamp? followed)
    {
        if (followed is not null)
        {
            // Only an explicitly foregrounded Desktop window can take over from the remembered one.
            // A ChatGPT-only window can change to Work without changing HWND, so revisit that case.
            var active = WindowStamp.ForWindow(foreground);
            if (active is null || !DesktopWindowDiscovery.IsHostWindow(active)) return (null, false);
            return (ComposerLocator.Read(active).Target, true);
        }
        foreach (var window in DesktopWindowDiscovery.Find().OrderByDescending(window => window.Handle == foreground))
        {
            var target = ComposerLocator.Read(window).Target;
            if (target is not null && (window.Handle == foreground || target.GapExposed))
                return (target, true);
        }
        return (null, true);
    }
}
