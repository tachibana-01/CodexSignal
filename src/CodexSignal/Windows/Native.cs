using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace CodexSignal.Windows;

internal static class Native
{
    internal const int NoActivate = 0x08000000;
    internal const int ToolWindow = 0x80;
    internal const int TransparentInput = 0x20;
    internal const int NoRedirectionBitmap = 0x00200000;
    internal const int Popup = unchecked((int)0x80000000);
    internal const int MouseActivate = 0x0021;
    internal const int LeftButtonUp = 0x0202;
    internal const int RightButtonUp = 0x0205;
    internal const int MaNoActivate = 3;

    internal static bool Place(nint hwnd, nint layerBelow, Int32Rect bounds)
    {
        nint owner = GetWindow(hwnd, 4); // GW_OWNER
        if (owner == 0 || !IsWindowVisible(owner) || IsIconic(owner)) return false;
        const uint noActivateOrOwnerReorder = 0x0010 | 0x0200;
        const uint noZOrder = 0x0004, show = 0x0040;
        // hWndInsertAfter denotes the window *above* the popup. Passing the owner here
        // puts the drawing underneath it. HWND_TOP would raise it across unrelated apps.
        bool seated = IsSeated(hwnd, layerBelow);
        bool visible = IsWindowVisible(hwnd);
        bool sameBounds = HasBounds(hwnd, bounds);
        if (!seated)
        {
            nint above = GetWindow(layerBelow, 3); // GW_HWNDPREV
            // Inserting after a topmost HWND can promote an ordinary popup to topmost.
            // At the boundary of that band, use the top of the ordinary windows instead.
            if (above != 0 && IsTopmost(above) && !IsTopmost(layerBelow))
                above = 0;
            // Move an existing drawing in the compositor without a hide/show pair. A newly
            // created surface stays hidden until its order above the host is verified.
            SetWindowPos(hwnd, above, bounds.X, bounds.Y, bounds.Width, bounds.Height, noActivateOrOwnerReorder);
            if (!IsSeated(hwnd, layerBelow)) return false;
            sameBounds = HasBounds(hwnd, bounds);
        }
        if (IsTopmost(hwnd) && !IsTopmost(owner)) return false;
        if (visible && sameBounds) return true;
        SetWindowPos(hwnd, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            noActivateOrOwnerReorder | noZOrder | (visible ? 0u : show));
        // A neighboring HWND can close or move while Windows dispatches WINDOWPOSCHANGED.
        // Accept the resulting placement only when its actual bounds, visibility and stack agree.
        return IsWindowVisible(hwnd) && HasBounds(hwnd, bounds) && IsSeated(hwnd, layerBelow) &&
            (!IsTopmost(hwnd) || IsTopmost(owner));
    }

    private static bool HasBounds(nint hwnd, Int32Rect bounds) => GetWindowRect(hwnd, out Edges current) &&
        current.Left == bounds.X && current.Top == bounds.Y && current.Right == bounds.X + bounds.Width &&
        current.Bottom == bounds.Y + bounds.Height;

    internal static bool IsDrawingSafe(nint hwnd, nint owner, Int32Rect bounds) =>
        GetWindow(hwnd, 4) == owner && IsWindowVisible(hwnd) && HasBounds(hwnd, bounds) &&
        IsSeated(hwnd, owner) && (!IsTopmost(hwnd) || IsTopmost(owner));

    // Invisible helper HWNDs take positions in Win32 Z-order but cannot paint or receive clicks.
    // Their creation and destruction must not move or hide a correctly seated strip.
    internal static bool IsSeated(nint hwnd, nint layerBelow)
    {
        nint above = GetWindow(layerBelow, 3);
        for (int i = 0; above != 0 && i < 128; i++, above = GetWindow(above, 3))
        {
            if (above == hwnd) return true;
            if (IsWindowVisible(above)) return false;
        }
        return false;
    }

    internal static string? HostPointerIssue(nint owner, nint visual, nint hit, nint panel, nint tip)
    {
        uint thread = GetWindowThreadProcessId(owner, out uint ownerProcess);
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        const uint modal = 0x02 | 0x04 | 0x08 | 0x10; // move-size, menu, system menu, popup menu
        if (thread == 0 || !GetGUIThreadInfo(thread, ref info)) return "HostInputUnavailable";
        if (!IsWindowEnabled(owner) || (info.Flags & modal) != 0 || info.MenuOwner != 0) return "HostModal";
        if (info.Capture != 0)
        {
            nint capture = GetAncestor(info.Capture, 2);
            if (capture == 0 || (capture != hit && capture != panel)) return "HostCapture";
        }
        // Chromium menus can leave the foreground, GUI menu flags and capture unchanged.
        // A visible popup owned by this exact host is available synchronously before UIA updates.
        nint window = GetWindow(owner, 3);
        for (int count = 0; window != 0 && count < 256; count++, window = GetWindow(window, 3))
        {
            if (window == visual || window == hit || window == panel || window == tip ||
                !IsWindowVisible(window) || GetWindow(window, 4) == 0 ||
                GetAncestor(window, 3) != owner || (GetWindowLongPtr(window, -16) & 0x80000000L) == 0) continue;
            GetWindowThreadProcessId(window, out uint process);
            if (process == ownerProcess && GetWindowRect(window, out var box) &&
                box.Right > box.Left && box.Bottom > box.Top &&
                DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked == 0)
                return "HostPopup";
        }
        return null;
    }

    internal static bool IsTopmost(nint hwnd) => (GetWindowLongPtr(hwnd, -20) & 8) != 0; // WS_EX_TOPMOST

    internal static nint RootAt(Point point) => GetAncestor(WindowFromPoint(new Pixel((int)point.X, (int)point.Y)), 2);

    internal static bool TryGetClientBounds(nint hwnd, out Rect bounds)
    {
        bounds = Rect.Empty;
        if (!GetClientRect(hwnd, out Edges client) || !ClientToScreen(hwnd, out Pixel origin) ||
            client.Right <= 0 || client.Bottom <= 0) return false;
        bounds = new Rect(origin.X, origin.Y, client.Right, client.Bottom);
        return true;
    }

    internal static uint? ReadScreenColor(Point point)
    {
        nint dc = GetDC(0);
        if (dc == 0) return null;
        try
        {
            uint value = GetPixel(dc, (int)point.X, (int)point.Y);
            return value == uint.MaxValue ? null : value;
        }
        finally { ReleaseDC(0, dc); }
    }

    internal static bool IsPressed(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;
    internal static nint ObserveMouse(MouseProc callback) => SetWindowsHookEx(14, callback, GetModuleHandle(null), 0); // WH_MOUSE_LL

    [StructLayout(LayoutKind.Sequential)] internal readonly record struct Pixel(int X, int Y);
    [StructLayout(LayoutKind.Sequential)] private struct Edges { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        internal uint Size, Flags;
        internal nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        internal Edges CaretBounds;
    }
    internal delegate bool EnumProc(nint window, nint parameter);
    internal delegate nint MouseProc(int code, nint message, nint data);

    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(nint window);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Edges bounds);
    [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumProc callback, nint parameter);
    [DllImport("user32.dll")] internal static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetClassName(nint window, StringBuilder name, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetWindowTextLength(nint window);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Edges rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint window, out Pixel point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Pixel point);
    [DllImport("user32.dll")] internal static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] internal static extern bool GetCursorPos(out Pixel point);
    [DllImport("user32.dll")] internal static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")] internal static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint SetWindowsHookEx(int type, MouseProc callback, nint module, uint thread);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] internal static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint context);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(nint context, int x, int y);
}
