using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Markup;

namespace CodexSignal.Localization;

internal enum UiLanguage { System, SimplifiedChinese, TraditionalChinese, English, Japanese }

internal static class L
{
    private sealed record Catalog(CultureInfo Culture, Dictionary<string, string> Text);
    private static readonly Catalog English = Load("en", "en-US");
    private static Catalog _active = English;
    internal static CultureInfo Culture => _active.Culture;

    internal static void Apply(UiLanguage preference)
    {
        UiLanguage selected = preference == UiLanguage.System ? Resolve(SystemDisplayLanguage()) : preference;
        var (tag, culture) = selected switch
        {
            UiLanguage.SimplifiedChinese => ("zh-Hans", "zh-CN"),
            UiLanguage.TraditionalChinese => ("zh-Hant", "zh-TW"),
            UiLanguage.Japanese => ("ja", "ja-JP"),
            _ => ("en", "en-US")
        };
        if (Culture.Name != culture) _active = tag == "en" ? English : Load(tag, culture);
    }

    internal static UiLanguage Resolve(string languageTag)
    {
        var parts = languageTag.ToLowerInvariant().Split('-');
        if (parts[0] == "ja") return UiLanguage.Japanese;
        if (parts[0] != "zh") return UiLanguage.English;
        // Only the script or region immediately after zh selects the writing system.
        return parts.ElementAtOrDefault(1) switch
        {
            "hant" or "cht" or "tw" or "hk" or "mo" => UiLanguage.TraditionalChinese,
            "hans" or "chs" => UiLanguage.SimplifiedChinese,
            { Length: 4 } => UiLanguage.English,
            _ => UiLanguage.SimplifiedChinese
        };
    }

    private static string SystemDisplayLanguage()
    {
        try { return CultureInfo.GetCultureInfo(GetUserDefaultUILanguage()).Name; }
        catch (CultureNotFoundException) { return CultureInfo.CurrentUICulture.Name; }
    }

    internal static string Get(string key) =>
        _active.Text.TryGetValue(key, out var value) ? value : English.Text[key];
    internal static string Format(string key, params object?[] args) => string.Format(Culture, Get(key), args);

    private static Catalog Load(string tag, string culture)
    {
        using var stream = typeof(L).Assembly.GetManifestResourceStream($"CodexSignal.Localization.{tag}.json")
            ?? throw new InvalidDataException($"Missing UI catalog: {tag}");
        return new(CultureInfo.GetCultureInfo(culture),
            JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? throw new InvalidDataException(tag));
    }

    [DllImport("kernel32")]
    private static extern ushort GetUserDefaultUILanguage();
}

[MarkupExtensionReturnType(typeof(string))]
public sealed class TextExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => L.Get(key);
}
