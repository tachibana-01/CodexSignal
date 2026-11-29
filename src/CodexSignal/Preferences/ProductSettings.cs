using CodexSignal.Telemetry;
using CodexSignal.Localization;

namespace CodexSignal.Preferences;

internal enum ThemePreference
{
    FollowCodex,
    Light,
    Dark
}

internal enum UsageScope { Session, Turn }

internal sealed record ProductSettings(
    bool Enabled = true,
    bool ShowInput = true,
    bool ShowOutput = true,
    bool ShowCache = true,
    bool ShowContext = true,
    ThemePreference Theme = ThemePreference.FollowCodex,
    bool ShowTooltips = true,
    bool StartWithHost = false,
    string? PinnedLink = null,
    bool ShowReasoning = false,
    UsageScope Scope = UsageScope.Session,
    UiLanguage Language = UiLanguage.System)
{
    internal bool HasVisibleMetrics => ShowInput || ShowOutput || ShowCache || ShowContext || ShowReasoning;

    internal static string? NormalizeLink(string? value) =>
        value is not null && RolloutMonitor.TryParseLocalLink(value, out Guid id) ? $"codex://threads/{id:D}" : null;

    internal ProductSettings Normalize()
    {
        ProductSettings sanitized = this with
        {
            Theme = Enum.IsDefined(Theme) ? Theme : ThemePreference.FollowCodex,
            Scope = Enum.IsDefined(Scope) ? Scope : UsageScope.Session,
            Language = Enum.IsDefined(Language) ? Language : UiLanguage.System,
            PinnedLink = NormalizeLink(PinnedLink)
        };
        return sanitized.HasVisibleMetrics ? sanitized : sanitized with
        {
            ShowInput = true, ShowOutput = true, ShowCache = true, ShowContext = true
        };
    }
}
