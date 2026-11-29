using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CodexSignal.Telemetry;

// The index locates a file. The caller independently verifies its committed session header.
internal sealed class RolloutStore
{
    private readonly string _sessions;
    private readonly string _archives;
    internal string Database { get; }

    internal RolloutStore(string sessions)
    {
        _sessions = Path.TrimEndingDirectorySeparator(ComparablePath(sessions));
        string home = Path.GetDirectoryName(_sessions)!;
        _archives = Path.Combine(home, "archived_sessions");
        Database = Path.Combine(home, "state_5.sqlite");
    }

    internal FileStream? OpenRoot(Guid id)
    {
        string? indexed = null;
        if (HasIndex())
        {
            try
            {
                ThreadIndex.Query(Database, "SELECT rollout_path FROM threads WHERE id=?1", id,
                    row => indexed = ThreadIndex.Column(row, 0));
            }
            catch (Exception error) when (error is InvalidDataException or DllNotFoundException or EntryPointNotFoundException)
            {
                // A locked or unreadable index may be about to identify another segment.
                return null;
            }
        }
        string? indexedName = null;
        if (!string.IsNullOrEmpty(indexed))
        {
            try { return Open(indexed); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            indexedName = OriginalName(indexed);
        }

        // An indexed filename continues to identify one segment after a move. With no
        // indexed name, recover only a unique filename belonging to the session ID.
        string? candidate = null;
        string ownerSuffix = $"-{id:D}";
        string pattern = $"rollout-*{id:D}*.jsonl*";
        foreach (var directory in new[] { _sessions, _archives })
        {
            var options = new EnumerationOptions { RecurseSubdirectories = directory == _sessions,
                IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
            try
            {
                foreach (string path in Directory.EnumerateFiles(directory, pattern, options))
                {
                    if (!path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) &&
                        !CompressedRollout.IsCompressedPath(path)) continue;
                    string original = OriginalName(path);
                    if (indexedName is not null && !original.Equals(indexedName, StringComparison.OrdinalIgnoreCase)) continue;
                    string stem = Path.GetFileNameWithoutExtension(original);
                    int separator = stem.LastIndexOf('_');
                    if (separator >= 0 && Guid.TryParseExact(stem.AsSpan(separator + 1), "D", out _))
                        stem = stem[..separator];
                    if (!stem.EndsWith(ownerSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (candidate is not null) return null;
                    candidate = path;
                }
            }
            catch (DirectoryNotFoundException) when (!Directory.Exists(directory)) { }
        }
        return candidate is null ? null : OpenExact(candidate);
    }

    private static string OriginalName(string path)
    {
        string name = Path.GetFileName(path);
        return CompressedRollout.IsCompressedPath(name) ? name[..^4] : name;
    }

    private bool HasIndex()
    {
        try { _ = File.GetAttributes(Database); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal FileStream Open(string path)
    {
        try { return OpenExact(path); }
        catch (IOException error) when (path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) &&
            error is FileNotFoundException or DirectoryNotFoundException)
        {
            // Compression replaces this exact segment. The same thread may have other segments.
            return OpenExact(path + ".zst");
        }
    }

    private FileStream OpenExact(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException();
        path = ComparablePath(path);
        string name = Path.GetFileName(path);
        if (!Allowed(path) || !name.StartsWith("rollout-", StringComparison.OrdinalIgnoreCase) ||
            (!name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) && !CompressedRollout.IsCompressedPath(name)) ||
            name.Contains(':')) throw new InvalidDataException();
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            if (!Allowed(FinalPath(stream.SafeFileHandle))) throw new InvalidDataException();
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private bool Allowed(string path) =>
        path.StartsWith(_sessions + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(_archives + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string ComparablePath(string value)
    {
        if (value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) value = @"\\" + value[8..];
        else if (value.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            if (value.Length < 7 || !char.IsAsciiLetter(value[4]) || value[5] != ':' || value[6] != '\\')
                throw new InvalidDataException();
            value = value[4..];
        }
        if (value.StartsWith(@"\\.\", StringComparison.Ordinal)) throw new InvalidDataException();
        return Path.GetFullPath(value);
    }

    private static string FinalPath(SafeFileHandle file)
    {
        var path = new StringBuilder(512);
        uint length = GetFinalPathNameByHandle(file, path, (uint)path.Capacity, 0);
        if (length >= path.Capacity)
        {
            path.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandle(file, path, (uint)path.Capacity, 0);
        }
        if (length == 0 || length >= path.Capacity) throw new IOException();
        return ComparablePath(path.ToString());
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint count, uint flags);
}
