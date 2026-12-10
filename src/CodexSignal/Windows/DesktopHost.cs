using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace CodexSignal.Windows;

internal sealed class DesktopHost : IDisposable
{
    private const int LaunchLookback = 32;
    private const int TokenSessionId = 12;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint Synchronize = 0x00100000;
    private const uint TokenQuery = 0x0008;
    private const uint WaitTimeout = 0x00000102;
    private const uint SnapshotProcesses = 0x00000002;
    private const uint WindowOwner = 4;
    private static readonly TimeSpan MaximumEventDelay = TimeSpan.FromSeconds(5);

    internal DesktopHost(int id, SafeWaitHandle process)
    {
        Id = id;
        Exited = new ProcessExitHandle(process);
    }

    internal int Id { get; }
    internal WaitHandle Exited { get; }
    internal bool HasExited => Exited.WaitOne(0);

    internal static DesktopHost? TryOpen(int pid) => OpenVerified(pid, knownWindow: 0, launch: null);

    internal static DesktopHost? TryOpenWindow(int pid, nint window) =>
        window == 0 ? null : OpenVerified(pid, window, launch: null);

    internal static DesktopHost? OpenActivation(int pid, long recordId)
    {
        var launches = ReadLaunches(recordId);
        if (launches.Count == 0 || launches[0].Id != pid) return null;
        var launch = launches[0];
        var started = launch.IsLauncher ? OpenLauncherChild(launch) : OpenVerified(pid, 0, launch);
        if (started is not null && HasOpenWindow(started.Id)) return started;

        // Windows can start a short-lived second instance to open an existing Desktop.
        // Its old main window still identifies the receiving process when hidden in the tray.
        DesktopHost? existing = null;
        foreach (var window in FindWindows())
        {
            if (OpenVerified(window.Id, window.Handle, launch) is not { } candidate) continue;
            if (existing is not null)
            {
                existing.Dispose();
                candidate.Dispose();
                return started;
            }
            existing = candidate;
        }
        if (existing is null) return started;
        started?.Dispose();
        return existing;
    }

    internal static bool HasOpenWindow(int pid) => FindWindows(openOnly: true).Any(window => window.Id == pid);

    internal static DesktopHost? FindOpen()
    {
        foreach (HostWindow window in FindWindows(openOnly: true))
            if (OpenVerified(window.Id, window.Handle, launch: null) is { } visibleHost) return visibleHost;
        return null;
    }

    public void Dispose() => Exited.Dispose();

    private static DesktopHost? OpenLauncherChild(LaunchEvidence launch)
    {
        using var launcher = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, launch.Id);
        if (!launcher.IsInvalid && WaitForSingleObject(launcher, 0) == WaitTimeout)
        {
            if (ReadProcessString(GetPackageFullName, launcher) != launch.Package ||
                !IsSameUserAndSession(launcher) ||
                !GetProcessTimes(launcher, out var created, out _, out _, out _) ||
                !launch.IsNear(DateTimeOffset.FromFileTime(created.Ticks))) return null;
            // The short-lived command launcher creates the desktop process before exiting.
            // Wait for that completion signal only if it is still running.
            if (WaitForSingleObject(launcher, (uint)MaximumEventDelay.TotalMilliseconds) != 0) return null;
        }

        DesktopHost? match = null;
        using var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot.IsInvalid) return null;
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        for (bool more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
        {
            if (entry.ParentId != launch.Id || entry.Id is 0 or > int.MaxValue || !IsDesktopEntry(entry.Executable)) continue;
            var candidate = OpenVerified((int)entry.Id, 0, launch);
            if (candidate is null) continue;
            if (match is not null)
            {
                match.Dispose();
                candidate.Dispose();
                return null;
            }
            match = candidate;
        }
        return match;
    }

    private static DesktopHost? OpenVerified(int id, nint knownWindow, LaunchEvidence? launch)
    {
        if (id <= 0) return null;
        SafeWaitHandle process = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, id);
        bool transferred = false;
        try
        {
            if (process.IsInvalid || WaitForSingleObject(process, 0) != WaitTimeout ||
                ReadProcessString(GetPackageFamilyName, process) != DesktopLaunchEvent.PackageFamily ||
                ReadProcessString(GetApplicationUserModelId, process) != DesktopLaunchEvent.ApplicationId ||
                ReadProcessString(GetPackageFullName, process) is not string package ||
                !FindDesktopEntry(process, package, out string executable) || !IsSameUserAndSession(process) ||
                !GetProcessTimes(process, out var nativeStart, out _, out _, out _)) return null;

            DateTimeOffset started = DateTimeOffset.FromFileTime(nativeStart.Ticks);
            bool proven = knownWindow != 0 ? ReadWindowProcess(knownWindow, new StringBuilder(64)) == id &&
                (launch is not { } activation || activation.Package == package && started <= activation.Recorded) :
                launch is { IsLauncher: true } launcher ? launcher.Package == package && launcher.IsNear(started) :
                launch is { } exact ? exact.Matches(id, package, executable, started) :
                ReadLaunches().Any(item => item.Matches(id, package, executable, started)) ||
                    FindWindows().Any(window => window.Id == id);
            if (!proven || WaitForSingleObject(process, 0) != WaitTimeout) return null;

            var host = new DesktopHost(id, process);
            transferred = true;
            return host;
        }
        catch (Exception error) when (error is ArgumentException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (!transferred) process.Dispose();
        }
    }

    private static bool FindDesktopEntry(SafeWaitHandle process, string package, out string executable)
    {
        executable = "";
        uint length = 0;
        if (GetPackagePathByFullName(package, ref length, null) != 122 || length is 0 or > 32768) return false;
        var folder = new StringBuilder((int)length);
        if (GetPackagePathByFullName(package, ref length, folder) != 0) return false;

        length = 512;
        var image = new StringBuilder((int)length);
        if (!QueryFullProcessImageNameW(process, 0, image, ref length))
        {
            if (Marshal.GetLastWin32Error() != 122) return false;
            length = 32768;
            image.EnsureCapacity((int)length);
            if (!QueryFullProcessImageNameW(process, 0, image, ref length)) return false;
        }
        string fullImage = image.ToString();
        executable = Path.GetFileName(fullImage);
        return IsDesktopEntry(executable) &&
            string.Equals(fullImage, Path.Combine(folder.ToString(), "app", executable), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDesktopEntry(string file) => file.Equals("ChatGPT.exe", StringComparison.OrdinalIgnoreCase) ||
        file.Equals("Codex.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsSameUserAndSession(SafeWaitHandle process)
    {
        bool tokenOpened = OpenProcessToken(process, TokenQuery, out var opened);
        using (opened)
        {
            if (!tokenOpened || opened.IsInvalid) return false;
            using var mine = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            using var theirs = new WindowsIdentity(opened.DangerousGetHandle());
            return mine.User is { } user && theirs.User is { } otherUser && user.Equals(otherUser) &&
                GetTokenInformation(mine.AccessToken, TokenSessionId, out uint localSession, sizeof(uint), out _) &&
                GetTokenInformation(opened, TokenSessionId, out uint otherSession, sizeof(uint), out _) &&
                localSession == otherSession;
        }
    }

    private static List<HostWindow> FindWindows(bool openOnly = false)
    {
        var windows = new List<HostWindow>();
        var seen = new HashSet<int>();
        var className = new StringBuilder(64);
        Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out uint foreground);
        bool foundDesktop = Native.EnumWindows((hwnd, _) =>
        {
            // Minimized windows retain WS_VISIBLE. Tray-hidden and destroyed windows do not.
            if (openOnly && !Native.IsWindowVisible(hwnd)) return true;
            if (ReadWindowProcess(hwnd, className) is int pid && seen.Add(pid))
            {
                var window = new HostWindow(hwnd, pid);
                if (pid == foreground) windows.Insert(0, window);
                else windows.Add(window);
            }
            return true;
        }, 0);
        return foundDesktop ? windows : [];
    }

    private static int? ReadWindowProcess(nint hwnd, StringBuilder className)
    {
        // A hidden or minimized primary window can still have a title and an unowned top-level HWND.
        if (Native.GetWindow(hwnd, WindowOwner) != 0 || Native.GetWindowTextLength(hwnd) == 0 ||
            Native.GetClassName(hwnd, className, className.Capacity) == 0 || className.ToString() != "Chrome_WidgetWin_1")
            return null;
        return Native.GetWindowThreadProcessId(hwnd, out uint pid) != 0 && pid is > 0 and <= int.MaxValue ? (int)pid : null;
    }

    private static List<LaunchEvidence> ReadLaunches(long? recordId = null)
    {
        var result = new List<LaunchEvidence>();
        try
        {
            string filter = recordId is long exact
                ? FormattableString.Invariant($"*[System[Provider[@Name='Microsoft-Windows-AppModel-Runtime'] and EventID=201 and EventRecordID={exact}]]")
                : DesktopLaunchEvent.HostQuery;
            var query = new EventLogQuery(DesktopLaunchEvent.Channel, PathType.LogName, filter) { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            int limit = recordId.HasValue ? 1 : LaunchLookback;
            for (int count = 0; count < limit; count++)
            {
                using EventRecord? record = reader.ReadEvent(TimeSpan.Zero);
                if (record is null) break;
                if (record.TimeCreated is not DateTime timestamp) continue;

                var root = XDocument.Parse(record.ToXml()).Root;
                if (root is null) continue;
                XNamespace ns = root.Name.Namespace;
                var data = root.Element(ns + "EventData")?.Elements(ns + "Data");
                if (data is null) continue;
                string? Field(string name) => data.FirstOrDefault(value => (string?)value.Attribute("Name") == name)?.Value;
                if (!int.TryParse(Field("ProcessID"), NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0 ||
                    Field("ApplicationName") != DesktopLaunchEvent.ApplicationId || Field("PackageName") is not { Length: > 0 } package ||
                    Path.GetFileName(Field("ImageName")) is not { Length: > 0 } image ||
                    !(IsDesktopEntry(image) || image.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase))) continue;
                result.Add(new(pid, package, image, new DateTimeOffset(timestamp)));
            }
        }
        catch (Exception error) when (error is EventLogException or UnauthorizedAccessException or SecurityException or System.Xml.XmlException)
        {
            // Named top-level windows remain usable even if this account cannot read the optional launch channel.
        }
        return result;
    }

    private static string? ReadProcessString(ProcessString read, SafeWaitHandle process)
    {
        var value = new StringBuilder(256);
        uint length = (uint)value.Capacity;
        return read(process, ref length, value) == 0 ? value.ToString() : null;
    }

    private readonly record struct LaunchEvidence(int Id, string Package, string Executable, DateTimeOffset Recorded)
    {
        internal bool IsLauncher => Executable.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase);
        internal bool IsNear(DateTimeOffset created) => (created - Recorded).Duration() <= MaximumEventDelay;
        internal bool Matches(int id, string package, string executable, DateTimeOffset created) =>
            Id == id && Package == package && string.Equals(Executable, executable, StringComparison.OrdinalIgnoreCase) &&
            Recorded >= created && Recorded - created <= MaximumEventDelay;
    }

    private readonly record struct HostWindow(nint Handle, int Id);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        internal uint Size;
        private uint _usage;
        internal uint Id;
        private nuint _heapId;
        private uint _moduleId, _threads;
        internal uint ParentId;
        private int _priority;
        private uint _flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Executable;
    }

    private sealed class ProcessExitHandle : WaitHandle
    {
        internal ProcessExitHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct FileTime
    {
        private readonly uint _low, _high;
        internal long Ticks => ((long)_high << 32) | _low;
    }

    private delegate int ProcessString(SafeWaitHandle process, ref uint characters, StringBuilder value);

    [DllImport("kernel32.dll")] private static extern SafeWaitHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
    [DllImport("kernel32.dll")] private static extern SafeWaitHandle CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(SafeWaitHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", ExactSpelling = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(SafeWaitHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(SafeWaitHandle process, out FileTime created,
        out FileTime exited, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(SafeWaitHandle process, uint flags, StringBuilder image, ref uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(SafeWaitHandle process, ref uint length, StringBuilder family);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeWaitHandle process, ref uint length, StringBuilder app);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFullName(SafeWaitHandle process, ref uint length, StringBuilder name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName(string package, ref uint length, StringBuilder? path);
    [DllImport("advapi32.dll")] private static extern bool OpenProcessToken(SafeWaitHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int type,
        out uint data, uint bytes, out uint returned);
}
