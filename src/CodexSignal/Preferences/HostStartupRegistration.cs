using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml.Linq;
using CodexSignal.Localization;
using CodexSignal.Windows;
using Microsoft.Win32;

namespace CodexSignal.Preferences;

internal sealed class StartupRegistrationException(string message, Exception? cause = null) : IOException(message, cause);

internal sealed class HostStartupRegistration
{
    internal const string Arguments = "--follow-host $(HostPid) $(LaunchRecord)";

    private const string Marker = "CodexSignal.HostStartup";
    internal static readonly XNamespace Schema = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private readonly string _taskName, _sid, _account, _legacyKey, _legacyName, _legacyApprovalKey;
    private readonly Func<string?> _processPath;

    internal HostStartupRegistration(string? taskName = null,
        string legacyKey = @"Software\Microsoft\Windows\CurrentVersion\Run", string legacyName = "CodexSignal",
        Func<string?>? processPath = null,
        string legacyApprovalKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run")
    {
        using var user = WindowsIdentity.GetCurrent();
        _sid = user.User!.Value;
        _account = user.Name;
        _taskName = taskName ?? "CodexSignal.HostStart." + _sid;
        _legacyKey = legacyKey;
        _legacyName = legacyName;
        _legacyApprovalKey = legacyApprovalKey;
        _processPath = processPath ?? (() => Environment.ProcessPath);
    }

    internal string Executable()
    {
        string? exe = _processPath();
        if (string.IsNullOrWhiteSpace(exe) || !Path.IsPathFullyQualified(exe) || !File.Exists(exe) ||
            !string.Equals(Path.GetFileName(exe), "CodexSignal.exe", StringComparison.OrdinalIgnoreCase))
            throw new StartupRegistrationException(L.Get("Settings.StartFromExe"));
        return Path.GetFullPath(exe);
    }

    internal sealed record Entry(string Xml, bool Owned, bool Enabled, string? Path, bool CurrentTrigger);

    internal Entry? Read() => WithFolder<Entry?>(folder =>
    {
        object? registered;
        try { registered = folder.GetTask(_taskName); }
        catch (Exception e) when (e.HResult == unchecked((int)0x80070002)) { return null; }
        try
        {
            string xml = ((dynamic)registered).Xml;
            var definition = XElement.Parse(xml);
            var info = definition.Element(Schema + "RegistrationInfo");
            string? user = (string?)definition.Element(Schema + "Principals")?.Element(Schema + "Principal")?.Element(Schema + "UserId");
            bool owned = (string?)info?.Element(Schema + "Source") == Marker &&
                (string?)info?.Element(Schema + "URI") == @"\" + _taskName &&
                (user == _sid || string.Equals(user, _account, StringComparison.OrdinalIgnoreCase));
            var trigger = definition.Element(Schema + "Triggers")?.Element(Schema + "EventTrigger");
            bool enabled = ((dynamic)registered).Enabled && (bool?)trigger?.Element(Schema + "Enabled") != false;
            var exec = definition.Element(Schema + "Actions")?.Element(Schema + "Exec");
            string? path = (string?)exec?.Element(Schema + "Command");
            return new(xml, owned, enabled, path, (string?)exec?.Element(Schema + "Arguments") == Arguments);
        }
        finally { Marshal.ReleaseComObject(registered); }
    });

    internal string Definition(string exe)
    {
        try
        {
            using var channel = new EventLogConfiguration(DesktopLaunchEvent.Channel);
            if (!channel.IsEnabled)
                throw new StartupRegistrationException(L.Get("Settings.EventLogDisabled"));
        }
        catch (Exception error) when (error is EventLogException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new StartupRegistrationException(L.Get("Settings.EventLogUnavailable"), error);
        }
        var subscription = new XElement("QueryList", new XElement("Query", new XAttribute("Id", "0"),
            new XAttribute("Path", DesktopLaunchEvent.Channel), new XElement("Select", new XAttribute("Path", DesktopLaunchEvent.Channel), DesktopLaunchEvent.StartupQuery)));
        XElement E(string name, params object[] values) => new(Schema + name, values);
        return E("Task", new XAttribute("version", "1.4"),
            E("RegistrationInfo", E("Author", "CodexSignal"), E("Description", L.Get("Settings.TaskDescription")),
                E("URI", @"\" + _taskName), E("Source", Marker)),
            E("Triggers", E("EventTrigger", E("Enabled", true), E("Subscription", subscription.ToString(SaveOptions.DisableFormatting)),
                E("ValueQueries", E("Value", new XAttribute("name", "HostPid"), DesktopLaunchEvent.PidQuery),
                    E("Value", new XAttribute("name", "LaunchRecord"), DesktopLaunchEvent.RecordQuery)))),
            E("Principals", E("Principal", new XAttribute("id", "CurrentUser"), E("UserId", _sid),
                E("LogonType", "InteractiveToken"), E("RunLevel", "LeastPrivilege"))),
            E("Settings", E("MultipleInstancesPolicy", "Parallel"), E("DisallowStartIfOnBatteries", false),
                E("StopIfGoingOnBatteries", false), E("ExecutionTimeLimit", "PT0S"),
                E("RestartOnFailure", E("Interval", "PT1M"), E("Count", 3))),
            E("Actions", new XAttribute("Context", "CurrentUser"), E("Exec", E("Command", exe), E("Arguments", Arguments)))
            ).ToString(SaveOptions.DisableFormatting);
    }

    internal void Write(Entry? prior, string? xml)
    {
        if (prior is { Owned: false }) throw new StartupRegistrationException(L.Get("Settings.TaskConflict"));
        if (xml is null && prior is null) return;
        WithFolder<object?>(folder =>
        {
            if (xml is null) folder.DeleteTask(_taskName, 0);
            else
            {
                // A creation race must fail instead of replacing the task that won the name.
                object registered = folder.RegisterTask(_taskName, xml, prior is null ? 2 : 4, _sid, null, 3, null);
                Marshal.ReleaseComObject(registered);
            }
            return null;
        });
    }

    private static T WithFolder<T>(Func<dynamic, T> action)
    {
        object? scheduler = null, folder = null;
        try
        {
            scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
            ((dynamic)scheduler).Connect();
            folder = ((dynamic)scheduler).GetFolder(@"\");
            return action(folder);
        }
        catch (COMException error)
        {
            throw new StartupRegistrationException(L.Get("Settings.SchedulerUnavailable"), error);
        }
        finally
        {
            if (folder is not null) Marshal.ReleaseComObject(folder);
            if (scheduler is not null) Marshal.ReleaseComObject(scheduler);
        }
    }

    internal string? OwnedLegacyCommand(bool wasEnabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(_legacyKey);
        if (key?.GetValue(_legacyName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string command ||
            key.GetValueKind(_legacyName) != RegistryValueKind.String || command.Length < 3 ||
            command[0] != '"' || command[^1] != '"') return null;
        string path = command[1..^1];
        if (path.Contains('"') || !Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetFileName(path), "CodexSignal.exe", StringComparison.OrdinalIgnoreCase)) return null;
        if (string.Equals(path, _processPath(), StringComparison.OrdinalIgnoreCase)) return command;
        if (!File.Exists(path)) return wasEnabled ? command : null;
        return FileVersionInfo.GetVersionInfo(path).ProductName == "CodexSignal" ? command : null;
    }

    internal bool LegacyApproved()
    {
        using var key = Registry.CurrentUser.OpenSubKey(_legacyApprovalKey);
        object? state = key?.GetValue(_legacyName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        // An absent approval is the default for an ordinary Run value. Migrate only a known enabled state.
        return state is null || state is byte[] { Length: >= 12 } bytes && BitConverter.ToUInt32(bytes) == 2;
    }

    internal bool RemoveLegacy(string expected)
    {
        using var key = Registry.CurrentUser.OpenSubKey(_legacyKey, writable: true);
        if (!Equals(key?.GetValue(_legacyName, null, RegistryValueOptions.DoNotExpandEnvironmentNames), expected)) return false;
        key!.DeleteValue(_legacyName);
        return true;
    }

    internal void RestoreLegacy(string expected)
    {
        using var key = Registry.CurrentUser.CreateSubKey(_legacyKey, writable: true);
        if (key.GetValue(_legacyName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not null)
            throw new StartupRegistrationException(L.Get("Settings.StartupChanged"));
        key.SetValue(_legacyName, expected, RegistryValueKind.String);
    }
}
