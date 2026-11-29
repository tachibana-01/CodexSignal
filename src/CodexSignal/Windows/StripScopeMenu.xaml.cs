using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using CodexSignal.Localization;
using CodexSignal.Preferences;

namespace CodexSignal.Windows;

internal sealed partial class StripScopeMenu : UserControl
{
    internal StripScopeMenu(UsageScope scope, OverlayColors colors, Action<UsageScope> select)
    {
        InitializeComponent();
        Language = XmlLanguage.GetLanguage(L.Culture.IetfLanguageTag);
        Resources["Ink"] = colors.Text;
        Resources["Secondary"] = colors.Secondary;
        Resources["Surface"] = colors.Panel;
        Resources["Line"] = colors.Border;
        Resources["Accent"] = colors.Accent;
        Resources["Hover"] = colors.MutedSurface;
        var selected = scope == UsageScope.Turn ? Turn : Session;
        selected.Tag = "selected";
        AutomationProperties.SetItemStatus(selected, L.Get("Strip.Menu.Selected"));
        Session.Click += (_, _) => select(UsageScope.Session);
        Turn.Click += (_, _) => select(UsageScope.Turn);
    }

    internal void ShowSaveError() => Heading.Text = L.Get("Strip.Menu.SaveError");
}
