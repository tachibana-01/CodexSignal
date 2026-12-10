using System.IO;
using System.Security;
using System.Text.Json;
using CodexSignal.Localization;

namespace CodexSignal.Preferences;

internal sealed class PreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    private readonly string _path;
    private readonly HostStartupRegistration _startup;
    private bool? _lastStartup;
    private string? _pendingLegacy;

    internal PreferencesStore() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CodexSignal", "settings.json"), new HostStartupRegistration()) { }

    internal PreferencesStore(string path, HostStartupRegistration startup)
    {
        _path = Path.GetFullPath(path);
        _startup = startup;
    }

    internal UiLanguage ReadLanguage() => ReadFile().Settings.Language;

    internal ProductSettings Load(bool forHostActivation = false)
    {
        var (settings, modern, legacyFlag) = ReadFile();
        bool enabled = false;
        if (!forHostActivation) _pendingLegacy = null;
        try
        {
            if (!modern && !forHostActivation)
            {
                _pendingLegacy = _startup.OwnedLegacyCommand(legacyFlag);
                enabled = _pendingLegacy is not null && _startup.LegacyApproved();
            }
            else if (modern && settings.StartWithHost && _startup.Read() is { Owned: true, Enabled: true } task)
            {
                enabled = !forHostActivation || string.Equals(task.Path, _startup.Executable(), StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or InvalidOperationException)
        {
            enabled = !forHostActivation && modern && settings.StartWithHost;
        }
        if (!forHostActivation) _lastStartup = enabled;
        return settings with { StartWithHost = enabled };
    }

    // Only the primary application migrates or repairs registration; reading settings never writes.
    internal ProductSettings ReconcileStartup()
    {
        var (settings, modern, legacyFlag) = ReadFile();
        string? legacy = _startup.OwnedLegacyCommand(legacyFlag);
        _pendingLegacy = modern ? null : legacy;
        bool desired = modern ? settings.StartWithHost : legacy is not null && _startup.LegacyApproved();
        if (!desired && legacy is null) { _lastStartup = false; return settings; }
        if (!modern && !desired)
        {
            RetireLegacy(settings, legacy!);
            return settings;
        }

        var before = _startup.Read();
        if (before is { Owned: false } && desired) throw new StartupRegistrationException(L.Get("Settings.TaskConflict"));
        bool externallyDisabled = before is { Owned: true, Enabled: false };
        bool effective = desired && !externallyDisabled;
        string? exe = effective ? _startup.Executable() : null;
        bool repair = effective && (before is not { CurrentTrigger: true } ||
            !string.Equals(before.Path, exe, StringComparison.OrdinalIgnoreCase));
        bool remove = !desired && before is { Owned: true, Enabled: true };
        if (repair || remove || legacy is not null)
            Commit(settings with { StartWithHost = effective }, before, repair ? _startup.Definition(exe!) : null,
                repair || remove, legacy);
        _pendingLegacy = null;
        _lastStartup = effective;
        return settings with { StartWithHost = effective };
    }

    internal void Save(ProductSettings settings)
    {
        var normalized = settings.Normalize();
        bool previous = _lastStartup ?? Load().StartWithHost;
        if (_pendingLegacy is not null && !normalized.StartWithHost)
        {
            RetireLegacy(normalized, _pendingLegacy);
            return;
        }
        if (previous == normalized.StartWithHost)
        {
            // Ordinary display changes do not need Task Scheduler.
            Commit(normalized, null, null, false, null, keepLegacyFlag: _pendingLegacy is not null);
            return;
        }

        var before = _startup.Read();
        var (_, _, legacyFlag) = ReadFile();
        string? legacy = _startup.OwnedLegacyCommand(legacyFlag);
        bool changeTask = normalized.StartWithHost || before is { Owned: true };
        string? xml = normalized.StartWithHost ? _startup.Definition(_startup.Executable()) : null;
        Commit(normalized, before, xml, changeTask, legacy);
        _pendingLegacy = null;
        _lastStartup = normalized.StartWithHost;
    }

    private void RetireLegacy(ProductSettings settings, string legacy)
    {
        HostStartupRegistration.Entry? registered;
        try { registered = _startup.Read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Migration never committed. The new off preference also rejects any previously queued host invocation.
            registered = null;
        }
        Commit(settings, registered, null, registered is { Owned: true }, legacy);
        _pendingLegacy = null;
        _lastStartup = false;
    }

    private (ProductSettings Settings, bool Modern, bool LegacyEnabled) ReadFile()
    {
        try
        {
            using var stream = File.OpenRead(_path);
            using var doc = JsonDocument.Parse(stream);
            var settings = doc.Deserialize<ProductSettings>(JsonOptions)?.Normalize() ?? new();
            bool modern = false, legacy = false;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (property.Name.Equals(nameof(ProductSettings.StartWithHost), StringComparison.OrdinalIgnoreCase)) modern = true;
                if (property.Name.Equals("StartWithWindows", StringComparison.OrdinalIgnoreCase))
                    legacy = property.Value.ValueKind == JsonValueKind.True;
            }
            return (settings, modern, legacy);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return (new(), false, false);
        }
    }

    private void Commit(ProductSettings settings, HostStartupRegistration.Entry? before, string? xml, bool changeTask, string? legacy,
        bool keepLegacyFlag = false)
    {
        string directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        string pending = Path.Combine(directory, $"settings-{Guid.NewGuid():N}.tmp");
        bool taskChanged = false, legacyRemoved = false;
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (keepLegacyFlag)
                {
                    var document = JsonSerializer.SerializeToNode(settings, JsonOptions)!.AsObject();
                    document.Remove(nameof(ProductSettings.StartWithHost));
                    document["StartWithWindows"] = true;
                    JsonSerializer.Serialize(stream, document, JsonOptions);
                }
                else JsonSerializer.Serialize(stream, settings, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            if (changeTask)
            {
                _startup.Write(before, xml);
                taskChanged = true;
            }
            if (legacy is not null) legacyRemoved = _startup.RemoveLegacy(legacy);
            File.Move(pending, _path, overwrite: true);
        }
        catch (Exception saveError)
        {
            var errors = new List<Exception> { saveError };
            if (legacyRemoved)
                try { _startup.RestoreLegacy(legacy!); }
                catch (Exception error) { errors.Add(error); }
            if (taskChanged)
                try { _startup.Write(_startup.Read(), before?.Xml); }
                catch (Exception error) { errors.Add(error); }
            if (errors.Count > 1) throw new StartupRegistrationException(L.Get("Settings.StartupRollback"), new AggregateException(errors));
            throw;
        }
        finally
        {
            try { File.Delete(pending); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
