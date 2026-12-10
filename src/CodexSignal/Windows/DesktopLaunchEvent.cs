namespace CodexSignal.Windows;

internal static class DesktopLaunchEvent
{
    internal const string PackageFamily = "OpenAI.Codex_2p2nqsd0c76g0";
    internal const string ApplicationId = PackageFamily + "!App";
    internal const string Channel = "Microsoft-Windows-AppModel-Runtime/Admin";
    internal const string PidQuery = "Event/EventData/Data[@Name='ProcessID']";
    internal const string RecordQuery = "Event/System/EventRecordID";
    private const string ProviderAndHost = "*[System[Provider[@Name='Microsoft-Windows-AppModel-Runtime'] and EventID=201] and " +
        "EventData[Data[@Name='ApplicationName']='" + ApplicationId + "'";
    internal const string HostQuery = ProviderAndHost + "]]";
    internal const string StartupQuery = ProviderAndHost +
        " and (Data[@Name='ImageName']='ChatGPT.exe' or Data[@Name='ImageName']='Codex.exe' or Data[@Name='ImageName']='cmd.exe')]]";
}
