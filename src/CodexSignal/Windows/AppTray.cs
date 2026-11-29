using System.Drawing;
using CodexSignal.Localization;
using Forms = System.Windows.Forms;

namespace CodexSignal.Windows;

internal sealed class AppTray : IDisposable
{
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly Forms.NotifyIcon _icon;
    private readonly Icon _appIcon;

    internal AppTray(RunDiagnostics diagnostics, Action showSettings, Action toggleEnabled, Func<bool> isEnabled,
        Action reposition, Action exit)
    {
        var show = Item("Tray.Show", toggleEnabled);
        Item("Tray.Settings", showSettings);
        Item("Tray.Reposition", reposition);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        var toggle = Item("Tray.Diagnostics", diagnostics.Toggle);
        var open = Item("Tray.OpenLog", diagnostics.ShowLog);
        _menu.Opening += (_, _) =>
        {
            foreach (Forms.ToolStripItem item in _menu.Items)
                if (item.Tag is string key) item.Text = L.Get(key);
            show.Checked = isEnabled();
            toggle.Checked = diagnostics.Enabled;
            open.Enabled = diagnostics.HasLog;
        };
        _menu.Items.Add(new Forms.ToolStripSeparator());
        Item("Tray.Exit", exit);
        using var iconData = typeof(AppTray).Assembly.GetManifestResourceStream("CodexSignal.AppIcon.ico")!;
        _appIcon = new Icon(iconData, Forms.SystemInformation.SmallIconSize);
        _icon = new Forms.NotifyIcon
        {
            Icon = _appIcon,
            Text = "CodexSignal 1.0",
            ContextMenuStrip = _menu,
            Visible = true
        };
        _icon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left) showSettings();
        };

        Forms.ToolStripMenuItem Item(string key, Action action)
        {
            var item = new Forms.ToolStripMenuItem(L.Get(key)) { Tag = key };
            item.Click += (_, _) => action();
            _menu.Items.Add(item);
            return item;
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _appIcon.Dispose();
    }

    internal void ShowStartupProblem() => _icon.ShowBalloonTip(6000, "CodexSignal",
        L.Get("App.StartupWarning"), Forms.ToolTipIcon.Warning);
}
