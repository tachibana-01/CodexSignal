namespace CodexSignal.Windows;

internal static class DesktopWindowDiscovery
{
    // Called off the dispatcher. Chrome's class name and title alone also identify
    // unrelated applications, so verify the package and native host process before probing UIA.
    internal static IReadOnlyList<WindowStamp> Find()
    {
        var windows = new List<WindowStamp>();
        var verified = new Dictionary<uint, bool>();
        bool enumerated = Native.EnumWindows((hwnd, _) =>
        {
            if (!NamedRenderer(hwnd) || WindowStamp.ForWindow(hwnd) is not { } stamp) return true;
            if (!verified.TryGetValue(stamp.ProcessId, out bool isHost))
            {
                using var host = DesktopHost.TryOpenWindow((int)stamp.ProcessId, hwnd);
                verified[stamp.ProcessId] = isHost = host is not null;
            }
            if (isHost) windows.Add(stamp);
            return true;
        }, 0);
        return enumerated ? windows : [];
    }

    internal static bool IsHostWindow(WindowStamp stamp)
    {
        if (!NamedRenderer(stamp.Handle) || !stamp.IsCurrent()) return false;
        using var host = DesktopHost.TryOpenWindow((int)stamp.ProcessId, stamp.Handle);
        return host is not null;
    }

    private static bool NamedRenderer(nint hwnd) =>
        ComposerLocator.IsChromiumWindow(hwnd) && Native.GetWindowTextLength(hwnd) > 0;
}
