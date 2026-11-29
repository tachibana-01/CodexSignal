using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace CodexSignal;

internal sealed class RunDiagnostics(bool enabled) : IDisposable
{
    private const long MaxLogBytes = 1024 * 1024;
    private static readonly string LogDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexSignal");

    internal static string LogPath { get; } = Path.Combine(LogDirectory, "diagnostics.log");
    internal bool Enabled { get; private set; } = enabled;
    internal bool HasLog => File.Exists(LogPath);

    private readonly Queue<(DateTimeOffset Time, bool Visible, string Reason)> _recentVisibility = new();
    private bool? _visible;

    internal void ObserveVisibility(bool visible, string reason)
    {
        if (_visible == visible) return;
        _visible = visible;
        if (Enabled) return;
        if (_recentVisibility.Count == 24) _recentVisibility.Dequeue();
        _recentVisibility.Enqueue((DateTimeOffset.UtcNow, visible, reason));
    }

    internal void Toggle() => SetEnabled(!Enabled);

    internal void SetEnabled(bool enabled)
    {
        if (Enabled == enabled) return;

        if (Enabled)
            Write("diagnostics=disabled");

        Enabled = enabled;
        if (Enabled)
        {
            Write("diagnostics=enabled");
            while (_recentVisibility.TryDequeue(out var transition))
                Write($"recentVisibility={(transition.Visible ? "visible" : "hidden")} at={transition.Time:O} reason={transition.Reason}");
        }
    }

    internal void Write(string message)
    {
        if (!Enabled) return;

        try
        {
            Directory.CreateDirectory(LogDirectory);
            using var stream = new FileStream(LogPath, FileMode.OpenOrCreate,
                FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length >= MaxLogBytes) stream.SetLength(0);
            stream.Seek(0, SeekOrigin.End);
            using var writer = new StreamWriter(stream);
            writer.WriteLine($"{DateTimeOffset.UtcNow:O} {message}");
            writer.Flush();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Enabled = false;
        }
    }

    internal void ShowLog()
    {
        if (!HasLog) return;

        try
        {
            using var editor = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"))
            {
                ArgumentList = { LogPath },
                UseShellExecute = false
            });
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            Write($"openDiagnostics={error.GetType().Name}");
        }
    }

    public void Dispose() => Enabled = false;
}
