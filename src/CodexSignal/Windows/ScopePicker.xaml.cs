using System.Windows.Controls;

namespace CodexSignal.Windows;

internal enum DetailScope { Session, Turn, Request, Timing }

internal partial class ScopePicker : UserControl
{
    internal ScopePicker(DetailScope selected, OverlayColors colors, Action<DetailScope> choose)
    {
        InitializeComponent();
        Resources["ScopeText"] = colors.Text;
        Resources["ScopeSecondary"] = colors.Secondary;
        Resources["ScopeSurface"] = colors.Panel;
        Resources["ScopeTrack"] = colors.MutedSurface;
        Resources["ScopeAccent"] = colors.Accent;
        Resources["ScopeDivider"] = colors.Border;
        foreach (var (option, scope) in new[] { (Session, DetailScope.Session), (Turn, DetailScope.Turn),
            (Request, DetailScope.Request), (Timing, DetailScope.Timing) })
        {
            option.IsChecked = selected == scope;
            option.Checked += (_, _) => choose(scope);
        }
    }
}
