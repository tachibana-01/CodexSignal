using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace CodexSignal.Windows;

// A message-only window lets a Scheduler activation hand its PID to the instance
// already serving this interactive desktop, even when the host has no window yet.
internal sealed class HostActivationWindow : IDisposable
{
    private const string Name = "CodexSignal.HostActivation.v1";
    private static readonly nint MessageOnly = -3;
    private static readonly uint Activation = RegisterWindowMessage(Name);
    private readonly HwndSource _source;
    private readonly HwndSourceHook _receive;

    internal HostActivationWindow(Func<int, bool> activated, string windowName = Name, Func<bool>? openSettings = null)
    {
        _receive = Receive;
        _source = new HwndSource(new HwndSourceParameters(windowName, 0, 0)
        {
            ParentWindow = MessageOnly, WindowStyle = 0, HwndSourceHook = _receive
        });

        nint Receive(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
        {
            if (Activation == 0 || message != Activation || wParam < 0 || (long)wParam > int.MaxValue) return 0;
            handled = true;
            bool accepted = wParam == 0 ? openSettings?.Invoke() == true : activated((int)wParam);
            return accepted ? 1 : 0;
        }
    }

    internal static bool TryNotify(int processId, string windowName = Name) =>
        processId > 0 && Send(processId, windowName);

    internal static bool TryOpenSettings(string windowName = Name) => Send(0, windowName);

    private static bool Send(int value, string windowName)
    {
        nint peer = FindWindowEx(MessageOnly, 0, null, windowName);
        return peer != 0 && Activation != 0 &&
            SendMessageTimeout(peer, Activation, value, 0, 0x0002 | 0x0020, 500, out var reply) != 0 && reply == 1;
    }

    public void Dispose() => _source.Dispose();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string text);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string? className, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint window, uint message, nint wParam, nint lParam,
        uint flags, uint milliseconds, out nint result);
}
