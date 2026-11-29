using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media.Imaging;
using CodexSignal.Localization;

namespace CodexSignal.Preferences;

internal sealed partial class SettingsWindow : Window
{
    private readonly Action<ProductSettings> _apply;
    private bool _savedEnabled;
    private UsageScope _savedScope;

    internal SettingsWindow(ProductSettings current, Action<ProductSettings> apply)
    {
        _apply = apply;
        _savedEnabled = current.Enabled;
        _savedScope = current.Scope;
        InitializeComponent();
        Language = XmlLanguage.GetLanguage(L.Culture.IetfLanguageTag);
        foreach (var (value, label) in new[]
        {
            (UiLanguage.System, "Settings.LanguageSystem"),
            (UiLanguage.SimplifiedChinese, "Settings.LanguageSimplified"),
            (UiLanguage.TraditionalChinese, "Settings.LanguageTraditional"),
            (UiLanguage.English, "Settings.LanguageEnglish"),
            (UiLanguage.Japanese, "Settings.LanguageJapanese")
        })
            LanguageBox.Items.Add(new ComboBoxItem { Tag = value, Content = L.Get(label) });

        Rect workArea = SystemParameters.WorkArea;
        Width = Math.Min(Width, workArea.Width);
        MinWidth = Math.Min(350, Width);
        MaxHeight = Math.Max(1, workArea.Height - 16);
        MinHeight = Math.Min(240, MaxHeight);
        using (Stream? icon = typeof(SettingsWindow).Assembly.GetManifestResourceStream("CodexSignal.AppIcon.ico"))
            if (icon is not null) Icon = BitmapFrame.Create(icon, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);

        SourceBox.SelectionChanged += (_, _) => ShowSource();
        ThemeBox.SelectionChanged += (_, _) => ApplyTheme();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || LanguageBox.IsDropDownOpen || ThemeBox.IsDropDownOpen ||
                SourceBox.IsDropDownOpen || ScopeBox.IsDropDownOpen) return;
            e.Handled = true;
            Close();
        };

        SetForm(current);
    }

    // A tray toggle can occur while this window is open with other unsaved edits.
    internal void SyncVisibility(bool enabled)
    {
        if (EnabledBox.IsChecked == _savedEnabled) EnabledBox.IsChecked = enabled;
        _savedEnabled = enabled;
    }

    internal void SyncScope(UsageScope scope)
    {
        if (ScopeBox.SelectedIndex == (int)_savedScope) ScopeBox.SelectedIndex = (int)scope;
        _savedScope = scope;
    }

    private void ShowSource()
    {
        bool manual = SourceBox.SelectedIndex == 1;
        ManualSection.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;
        FollowHint.Visibility = manual ? Visibility.Collapsed : Visibility.Visible;
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void ApplyTheme()
    {
        // In follow mode the independent settings window uses the Windows application theme.
#pragma warning disable WPF0001 // The framework's per-window Fluent theme also styles native chrome.
        ThemeMode = SystemParameters.HighContrast ? ThemeMode.System : (ThemePreference)ThemeBox.SelectedIndex switch
        {
            ThemePreference.Dark => ThemeMode.Dark,
            ThemePreference.Light => ThemeMode.Light,
            _ => ThemeMode.System
        };
#pragma warning restore WPF0001
    }

    private void SetForm(ProductSettings settings)
    {
        EnabledBox.IsChecked = settings.Enabled;
        InputBox.IsChecked = settings.ShowInput;
        OutputBox.IsChecked = settings.ShowOutput;
        CacheBox.IsChecked = settings.ShowCache;
        ContextBox.IsChecked = settings.ShowContext;
        ReasoningBox.IsChecked = settings.ShowReasoning;
        LanguageBox.SelectedValue = settings.Language;
        ThemeBox.SelectedIndex = (int)settings.Theme;
        ScopeBox.SelectedIndex = (int)settings.Scope;
        TooltipsBox.IsChecked = settings.ShowTooltips;
        StartupBox.IsChecked = settings.StartWithHost;
        PinnedLink.Text = settings.PinnedLink ?? "";
        SourceBox.SelectedIndex = settings.PinnedLink is null ? 0 : 1;
        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void Cancel(object sender, RoutedEventArgs e) => Close();
    private void Reset(object sender, RoutedEventArgs e) => SetForm(new ProductSettings());

    private void Save(object sender, RoutedEventArgs e)
    {
        string source = SourceBox.SelectedIndex == 1 ? PinnedLink.Text.Trim() : "";
        string? link = ProductSettings.NormalizeLink(source);
        if (source.Length != 0 && link is null)
        {
            SetError(L.Get("Settings.InvalidLink"));
            PinnedLink.Focus();
            return;
        }
        var settings = new ProductSettings(
            EnabledBox.IsChecked == true, InputBox.IsChecked == true, OutputBox.IsChecked == true,
            CacheBox.IsChecked == true, ContextBox.IsChecked == true, (ThemePreference)ThemeBox.SelectedIndex,
            TooltipsBox.IsChecked == true, StartupBox.IsChecked == true, link, ReasoningBox.IsChecked == true,
            (UsageScope)ScopeBox.SelectedIndex, Language: (UiLanguage)LanguageBox.SelectedValue);
        if (!settings.HasVisibleMetrics)
        {
            SetError(L.Get("Settings.NoMetrics"));
            InputBox.Focus();
            return;
        }
        try
        {
            _apply(settings);
            Close();
        }
        catch (StartupRegistrationException error) { SetError(error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or
            InvalidOperationException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
        {
            SetError(L.Get("Settings.SaveFailed"));
        }
    }

    private void SetError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        UIElementAutomationPeer.FromElement(ErrorText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
