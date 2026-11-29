using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace CodexSignal.Selection;

internal readonly record struct DesktopSelectionResult(Guid? SessionId, bool IsConfirmedBlank);

// The caller independently classifies the foreground window and its peers.
// Electron window IDs and Win32 HWNDs belong to different namespaces.
internal sealed class DesktopSelection(string codexHome, string? desktopLogRoot = null)
{
    private const string OwnerSync = "[electron-message-handler] IAB_LIFECYCLE received browser sidebar owner sync ";
    private const string Registered = "[browser-session-registry] IAB_LIFECYCLE registered browser sidebar window ";
    private const string Removed = "[browser-session-registry] IAB_LIFECYCLE removed browser session window ";
    private const string LocalRoute = "/local/";
    private const int MaximumRouteLine = 1024 * 1024;
    private readonly byte[] routeBuffer = new byte[64 * 1024];
    private readonly string indexPath = Path.Combine(codexHome, "session_index.jsonl");
    private readonly string logRoot = desktopLogRoot ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Packages", "OpenAI.Codex_2p2nqsd0c76g0", "LocalCache", "Local", "Codex", "Logs");
    private readonly Dictionary<string, LogTail> tails = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, Route> observedRoutes = new();
    private uint processId;
    private DateTimeOffset processStarted;
    private DateTimeOffset lastUnknownWindow;
    private (long Length, DateTime Create, DateTime Write)? indexStamp;
    private Dictionary<string, Guid?> titleIds = new(StringComparer.Ordinal);
    internal string LastReason { get; private set; } = "Waiting";

    public Guid? Read(uint desktopProcessId, string windowChatTitle, int verifiedChatGptWindows = 0) =>
        ReadState(desktopProcessId, windowChatTitle, verifiedChatGptWindows, isBlankComposer: false).SessionId;

    public DesktopSelectionResult ReadState(
        uint desktopProcessId, string? windowChatTitle, int verifiedChatGptWindows, bool isBlankComposer,
        IReadOnlyList<string>? otherWorkTitles = null)
    {
        if (desktopProcessId == 0 || desktopProcessId > int.MaxValue || verifiedChatGptWindows < 0)
            return Unknown("InvalidScope");

        try
        {
            using var process = Process.GetProcessById((int)desktopProcessId);
            var started = new DateTimeOffset(process.StartTime.ToUniversalTime());
            if (desktopProcessId != processId || started != processStarted)
            {
                tails.Clear();
                observedRoutes.Clear();
                processId = desktopProcessId;
                processStarted = started;
                lastUnknownWindow = default;
            }

            var routes = ReadRoutes();
            if (process.HasExited) return Unknown("ProcessExited");
            int workPeers = otherWorkTitles?.Count ?? 0;
            Route[] candidates = routes.Values.Where(route => route.Kind != RouteKind.ChatGpt).ToArray();
            if (candidates.Length != workPeers + 1)
                return Unknown("WorkOwnerCountMismatch");

            Route[] chats = routes.Values.Where(route => route.Kind == RouteKind.ChatGpt).ToArray();
            // With a single Work window, older ChatGPT routes can outlive a closed peer.
            // A multi-Work binding requires complete agreement across both sets of windows.
            if (workPeers > 0 ? chats.Length != verifiedChatGptWindows :
                chats.Length < verifiedChatGptWindows ||
                chats.Count(chat => chat.Timestamp >= candidates[0].Timestamp) > verifiedChatGptWindows)
                return Unknown("ChatPeerCountMismatch");
            if (isBlankComposer)
            {
                if (workPeers != 0 || candidates[0].Kind != RouteKind.Root) return Unknown("BlankOwnerUnconfirmed");
                LastReason = "BlankVerified";
                return new(null, true);
            }

            if (candidates.Any(route => route.Kind != RouteKind.Local)) return Unknown("UnresolvedOwner");
            if (string.IsNullOrWhiteSpace(windowChatTitle)) return Unknown("MissingDocumentTitle");
            if (!ReadTitleIds()) return Unknown("IndexIncomplete");
            if (!titleIds.TryGetValue(windowChatTitle, out var selected) || selected is not Guid id)
                return Unknown("TitleMissingOrAmbiguous");

            var remaining = candidates.Select(route => route.ThreadId).ToHashSet();
            if (remaining.Count != candidates.Length || !remaining.Remove(id)) return Unknown("TitleRouteMismatch");
            if (otherWorkTitles is not null)
                foreach (var title in otherWorkTitles)
                    if (string.IsNullOrWhiteSpace(title) || !titleIds.TryGetValue(title, out var peerId) ||
                        peerId is null || !remaining.Remove(peerId))
                        return Unknown("PeerTitleRouteMismatch");
            LastReason = "LocalVerified";
            return new DesktopSelectionResult(id, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                   InvalidOperationException or Win32Exception or JsonException)
        {
            indexStamp = null;
            return Unknown(ex is JsonException ? "IndexInvalid" : "EvidenceUnavailable");
        }
    }

    private DesktopSelectionResult Unknown(string reason)
    {
        LastReason = reason;
        return default;
    }

    private Dictionary<int, Route> ReadRoutes()
    {
        DateTime firstDay = processStarted.UtcDateTime.Date;
        DateTime lastDay = DateTime.UtcNow.Date;
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (DateTime date = firstDay; date <= lastDay; date = date.AddDays(1))
        {
            string directory = Path.Combine(logRoot, date.ToString("yyyy", CultureInfo.InvariantCulture),
                date.ToString("MM", CultureInfo.InvariantCulture), date.ToString("dd", CultureInfo.InvariantCulture));
            try
            {
                files.UnionWith(Directory.EnumerateFiles(directory, $"codex-desktop-*-{processId}-t*-i*-*.log"));
            }
            catch (DirectoryNotFoundException)
            {
                // The app did not create a log directory that day.
            }
        }

        foreach (string path in tails.Keys.Where(path => !files.Contains(path)).ToArray())
            tails.Remove(path);

        var routes = new Dictionary<int, Route>();
        foreach (string path in files)
        {
            if (!tails.TryGetValue(path, out var tail))
                tails[path] = tail = new LogTail();
            ReadTail(path, tail);
            foreach (var (windowId, route) in tail.Routes)
                SetLatest(routes, windowId, route);
        }

        foreach (var (windowId, route) in routes)
            SetLatest(observedRoutes, windowId, route);

        var current = new Dictionary<int, Route>();
        foreach (var (windowId, observed) in observedRoutes)
        {
            if (observed.Kind == RouteKind.Removed) continue;
            // An unavailable source still occupies a slot. Restore its owner only after
            // the latest unsuperseded record can be independently read from a live file.
            current[windowId] = routes.TryGetValue(windowId, out var route) && observed == route &&
                observed.Timestamp > lastUnknownWindow ? observed : new Route(observed.Timestamp, RouteKind.Unknown);
        }
        return current;
    }

    private void ReadTail(string path, LogTail tail)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = stream.Length;
        DateTime created = File.GetCreationTimeUtc(stream.SafeFileHandle);
        DateTime written = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
        if (length == tail.Offset && created == tail.Created && written == tail.Written) return;
        if (created != tail.Created || length <= tail.Offset || !tail.CheckpointsMatch(stream))
        {
            tail.Created = created;
            tail.Offset = 0;
            tail.Pending.SetLength(0);
            tail.Routes.Clear();
        }

        // A quiet peer's last owner sync can be far from EOF even while the selected window is busy.
        // Stream this process's file once on startup, then consume every appended byte from its cursor.
        stream.Position = tail.Offset;
        while (tail.Offset < length)
        {
            int count = (int)Math.Min(routeBuffer.Length, length - tail.Offset);
            stream.ReadExactly(routeBuffer.AsSpan(0, count));
            ReadOnlySpan<byte> remaining = routeBuffer.AsSpan(0, count);
            while (!remaining.IsEmpty)
            {
                int newline = remaining.IndexOf((byte)'\n');
                var part = newline < 0 ? remaining : remaining[..newline];
                if (newline >= 0 && tail.Pending.Length == 0) Consume(part);
                else
                {
                    // Keep a bounded prefix. An incomplete owner record still invalidates its old route.
                    int keep = Math.Min(part.Length, MaximumRouteLine - (int)tail.Pending.Length);
                    tail.Pending.Write(part[..keep]);
                    if (newline >= 0)
                    {
                        Consume(tail.Pending.GetBuffer().AsSpan(0, (int)tail.Pending.Length));
                        tail.Pending.SetLength(0);
                    }
                }
                if (newline < 0) break;
                remaining = remaining[(newline + 1)..];
            }
            tail.Offset += count;
        }
        tail.SaveCheckpoints(stream);
        tail.Written = written;

        void Consume(ReadOnlySpan<byte> line)
        {
            if (line.IndexOf("IAB_LIFECYCLE"u8) >= 0)
                ReadRouteLine(Encoding.UTF8.GetString(line).TrimEnd('\r'), tail.Routes);
        }
    }

    private void ReadRouteLine(string line, Dictionary<int, Route> routes)
    {
        int timestampEnd = line.IndexOf(' ');
        int markerStart = timestampEnd < 0 ? -1 : line.IndexOf(' ', timestampEnd + 1) + 1;
        if (markerStart <= 0) return;
        var message = line.AsSpan(markerStart);
        string? marker = message.StartsWith(OwnerSync, StringComparison.Ordinal) ? OwnerSync :
            message.StartsWith(Removed, StringComparison.Ordinal) ? Removed :
            message.StartsWith(Registered, StringComparison.Ordinal) ? Registered : null;
        if (marker is null || !DateTimeOffset.TryParse(line.AsSpan(0, timestampEnd), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var timestamp) || timestamp < processStarted)
            return;

        ReadOnlySpan<char> fields = message[marker.Length..];
        if (!int.TryParse(Field(fields, "windowId"), NumberStyles.None, CultureInfo.InvariantCulture, out int windowId) ||
            windowId <= 0)
        {
            // An owner change with no usable window ID might invalidate any cached route.
            if (timestamp > lastUnknownWindow)
                lastUnknownWindow = timestamp;
            return;
        }

        Route state;
        if (marker == Removed) state = new(timestamp, RouteKind.Removed);
        else if (marker == Registered) state = new(timestamp, RouteKind.Unknown);
        else
        {
            ReadOnlySpan<char> path = Field(fields, "ownerRoutePath");
            if (path.StartsWith(LocalRoute, StringComparison.Ordinal) &&
                Guid.TryParseExact(path[LocalRoute.Length..], "D", out var threadId) && threadId != Guid.Empty)
                state = new(timestamp, RouteKind.Local, threadId);
            else state = new(timestamp, IsChatGptRoute(path) ? RouteKind.ChatGpt :
                path.SequenceEqual("/") ? RouteKind.Root : RouteKind.Unknown);
        }
        SetLatest(routes, windowId, state);
    }

    private static bool IsChatGptRoute(ReadOnlySpan<char> path)
    {
        if (!path.StartsWith("/c/", StringComparison.Ordinal)) return false;
        var id = path[3..];
        const string temporary = "?temporary-chat=true";
        if (id.EndsWith(temporary, StringComparison.Ordinal))
        {
            id = id[..^temporary.Length];
            // Temporary chats can first have a client-local ID before receiving a server ID.
            const string localPrefix = "local-chatgpt%3A";
            if (id.StartsWith(localPrefix, StringComparison.Ordinal)) id = id[localPrefix.Length..];
        }
        return id.Length == 36 && Guid.TryParseExact(id, "D", out var chatId) && chatId != Guid.Empty;
    }

    private static ReadOnlySpan<char> Field(ReadOnlySpan<char> fields, string name)
    {
        foreach (Range range in fields.Split(' '))
        {
            var field = fields[range];
            if (field.Length > name.Length && field[name.Length] == '=' &&
                field[..name.Length].Equals(name, StringComparison.Ordinal))
                return field[(name.Length + 1)..];
        }
        return ReadOnlySpan<char>.Empty;
    }

    private static void SetLatest(Dictionary<int, Route> routes, int windowId, Route route)
    {
        if (!routes.TryGetValue(windowId, out var previous) || route.Timestamp > previous.Timestamp)
            routes[windowId] = route;
        else if (route.Timestamp == previous.Timestamp && route != previous)
            routes[windowId] = new Route(route.Timestamp, RouteKind.Unknown);
    }

    private bool ReadTitleIds()
    {
        using var stream = File.Open(indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var stamp = (stream.Length, File.GetCreationTimeUtc(stream.SafeFileHandle), File.GetLastWriteTimeUtc(stream.SafeFileHandle));
        if (stamp == indexStamp)
            return true;

        using var reader = new StreamReader(stream);
        var titlesById = new Dictionary<Guid, string>();
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            using var json = JsonDocument.Parse(line);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("id", out var idElement) ||
                idElement.ValueKind != JsonValueKind.String || !idElement.TryGetGuid(out var id) ||
                !json.RootElement.TryGetProperty("thread_name", out var titleElement) ||
                titleElement.ValueKind != JsonValueKind.String)
                return false;

            titlesById[id] = titleElement.GetString()!;
        }
        if (stamp != (stream.Length, File.GetCreationTimeUtc(stream.SafeFileHandle), File.GetLastWriteTimeUtc(stream.SafeFileHandle)))
            return false;

        var unique = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        foreach (var (id, title) in titlesById)
        {
            if (!unique.TryAdd(title, id))
                unique[title] = null;
        }
        titleIds = unique;
        indexStamp = stamp;
        return true;
    }

    private sealed class LogTail
    {
        private const int CheckpointBytes = 128;
        private readonly byte[] head = new byte[CheckpointBytes], end = new byte[CheckpointBytes];
        public long Offset { get; set; }
        public DateTime Created { get; set; }
        public DateTime Written { get; set; }
        public MemoryStream Pending { get; } = new();
        public Dictionary<int, Route> Routes { get; } = new();

        // A truncate/refill between polls can grow beyond the previous cursor and
        // preserve the file's creation time. Check both ends of the consumed range.
        public bool CheckpointsMatch(FileStream stream)
        {
            int count = (int)Math.Min(Offset, CheckpointBytes);
            if (count == 0) return true;
            Span<byte> bytes = stackalloc byte[count];
            stream.Position = 0;
            stream.ReadExactly(bytes);
            if (!bytes.SequenceEqual(head.AsSpan(0, count))) return false;
            stream.Position = Offset - count;
            stream.ReadExactly(bytes);
            return bytes.SequenceEqual(end.AsSpan(0, count));
        }

        public void SaveCheckpoints(FileStream stream)
        {
            int count = (int)Math.Min(Offset, CheckpointBytes);
            stream.Position = 0;
            stream.ReadExactly(head.AsSpan(0, count));
            stream.Position = Offset - count;
            stream.ReadExactly(end.AsSpan(0, count));
        }
    }

    private enum RouteKind { Unknown, Local, ChatGpt, Root, Removed }
    private readonly record struct Route(DateTimeOffset Timestamp, RouteKind Kind, Guid? ThreadId = null);
}
