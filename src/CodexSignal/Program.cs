using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using CodexSignal.Preferences;
using CodexSignal.Telemetry;
using CodexSignal.Windows;
using CodexSignal.Localization;
using Forms = System.Windows.Forms;

namespace CodexSignal;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var store = new PreferencesStore();
        if (args.Length == 1 && args[0] is "--help" or "-h")
        {
            L.Apply(store.ReadLanguage());
            ShowNotice("CodexSignal 1.0.1", L.Get("App.Help") + "\n\n" +
                "CodexSignal [--diagnose] [--pin codex://threads/<uuid>]", Forms.TaskDialogIcon.None);
            return 0;
        }

        bool diagnose = false;
        string? link = null;
        int? activationPid = null;
        long? activationRecord = null;
        if (args.Length is 2 or 3 && args[0] == "--follow-host" &&
            int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int pid) && pid > 0)
        {
            activationPid = pid;
            if (args.Length == 3)
            {
                if (!long.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out long record) || record <= 0)
                    return 2;
                activationRecord = record;
            }
        }
        else
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--diagnose" && !diagnose) diagnose = true;
                else if (args[i] == "--pin" && link is null && i + 1 < args.Length &&
                    RolloutMonitor.TryParseLocalLink(args[++i], out _)) link = args[i];
                else return 2;
            }
        }

        if (activationPid.HasValue && !store.Load(forHostActivation: true).StartWithHost) return 0;
        using var verified = activationPid is int candidate
            ? activationRecord is long recordId ? DesktopHost.OpenActivation(candidate, recordId) : DesktopHost.TryOpen(candidate)
            : null;
        if (activationPid.HasValue && verified is null) return 0;
        using var instance = new Mutex(false, @"Local\CodexSignal-Phase1");
        if (!Acquire(instance, 0))
        {
            if (verified is null)
                return args.Length == 0 && HostActivationWindow.TryOpenSettings() ? 0 : 3;
            var deadline = Stopwatch.StartNew();
            do
            {
                if (verified.HasExited || HostActivationWindow.TryNotify(verified.Id)) return 0;
                if (deadline.Elapsed >= TimeSpan.FromSeconds(8)) return 1;
            } while (!Acquire(instance, 125));
        }

        try
        {
            string? home = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (string.IsNullOrWhiteSpace(home))
                home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            L.Apply(store.ReadLanguage());
            ProductSettings preferences;
            bool registrationProblem = false;
            try { preferences = activationPid.HasValue ? store.Load(forHostActivation: true) : store.ReconcileStartup(); }
            catch (Exception error) when (IsSettingsError(error))
            {
                if (activationPid.HasValue) return 0;
                preferences = store.Load();
                registrationProblem = true;
            }
            if (verified is not null && (!preferences.StartWithHost || verified.HasExited)) return 0;
            using var diagnostics = new RunDiagnostics(diagnose);
            SignalLoop? signal = null;
            SettingsWindow? settings = null;
            AppTray? tray = null;
            bool quitting = false;
            using var lifetime = new HostLifetime(DesktopHost.FindOpen, Quit);
            lifetime.WindowChanged += SetHostOpen;
            using var activation = new HostActivationWindow(hostPid =>
            {
                if (quitting || app.Dispatcher.HasShutdownStarted) return false;
                if (!preferences.StartWithHost) return true;
                return DesktopHost.TryOpen(hostPid) is { } host && lifetime.TryAttach(host);
            }, openSettings: () =>
            {
                if (quitting || signal is not null || app.Dispatcher.HasShutdownStarted) return false;
                app.Dispatcher.BeginInvoke(OpenSettings);
                return true;
            });
            diagnostics.Write($"application=start version=1.0.1 launch={(verified is null ? "manual" : "host")}");
            try
            {
                if (!lifetime.TryAttach(verified))
                {
                    if (verified is not null) return 0;
                    ShowTray();
                    OpenSettings();
                }
                return app.Run();
            }
            finally
            {
                signal?.Dispose();
                tray?.Dispose();
                diagnostics.Write("application=exit");
            }

            void SetHostOpen(bool open)
            {
                if (!open)
                {
                    tray?.Dispose();
                    tray = null;
                    signal?.Dispose();
                    signal = null;
                    settings?.Close();
                    diagnostics.Write("monitor=suspended");
                    return;
                }
                ShowTray();
                signal = new SignalLoop(home, RuntimePreferences(), diagnostics);
                signal.ScopeRequested += scope =>
                {
                    Save(preferences with { Scope = scope }, keepLaunchLink: true);
                    settings?.SyncScope(scope);
                };
                signal.Start();
                diagnostics.Write("monitor=active");
            }

            void ShowTray()
            {
                if (tray is not null) return;
                tray = new AppTray(diagnostics, OpenSettings, ToggleOverlay, () => preferences.Enabled,
                    () => signal?.Relocate(), Quit);
                if (registrationProblem) tray.ShowStartupProblem();
                registrationProblem = false;
            }

            void Quit()
            {
                quitting = true;
                app.Shutdown();
            }

            void OpenSettings()
            {
                if (settings is not null)
                {
                    if (settings.WindowState == WindowState.Minimized) settings.WindowState = WindowState.Normal;
                    settings.Activate();
                    return;
                }
                settings = new SettingsWindow(preferences, updated => Save(updated, keepLaunchLink: false));
                settings.Closed += (_, _) =>
                {
                    settings = null;
                    // Desktop may have opened while this offline settings window was in use.
                    if (!quitting && !lifetime.IsAttached && !lifetime.TryAttach()) Quit();
                };
                settings.Show();
                settings.Activate();
            }

            ProductSettings RuntimePreferences() => link is null ? preferences : preferences with { PinnedLink = link };

            void Save(ProductSettings updated, bool keepLaunchLink)
            {
                store.Save(updated);
                if (preferences.Language != updated.Language) L.Apply(updated.Language);
                preferences = updated;
                if (!keepLaunchLink) link = null;
                signal?.ApplySettings(RuntimePreferences());
            }

            void ToggleOverlay()
            {
                try
                {
                    Save(preferences with { Enabled = !preferences.Enabled }, keepLaunchLink: true);
                    settings?.SyncVisibility(preferences.Enabled);
                }
                catch (Exception error) when (IsSettingsError(error))
                {
                    ShowNotice("CodexSignal", L.Get("App.SaveFailed"), Forms.TaskDialogIcon.Warning);
                }
            }
        }
        finally { instance.ReleaseMutex(); }
    }

    private static void ShowNotice(string title, string message, Forms.TaskDialogIcon icon)
    {
        Forms.Application.EnableVisualStyles();
        Forms.TaskDialog.ShowDialog(new Forms.TaskDialogPage
        {
            Caption = title, Text = message, Icon = icon, AllowCancel = true,
            Buttons = { new Forms.TaskDialogButton(L.Get("App.Close")) }
        });
    }

    private static bool Acquire(Mutex mutex, int timeout)
    {
        try { return mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }

    private static bool IsSettingsError(Exception error) => error is IOException or UnauthorizedAccessException or
        System.Security.SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception or
        System.Runtime.InteropServices.COMException;
}
