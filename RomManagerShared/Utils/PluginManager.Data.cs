using Microsoft.Extensions.Logging;
using RomManagerShared.Base;
using RomManagerShared.Base.Database;
using RomManagerShared.Configuration;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;

namespace RomManagerShared.Utils;

// Plugin data folders, settings and zip import.
public sealed partial class PluginManager
{
    /// <summary>Where covers set through <see cref="IPluginContext.UpdateMetadataAsync"/> are kept: next to the database.</summary>
    internal static string CoversDirectory() =>
        CoversRootOverride ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(AppDbContext.GetDbPath()))!, "Covers");

    /// <summary>Tests point covers somewhere private.</summary>
    internal static string? CoversRootOverride { get; set; }

    /// <summary>Folder holding one data folder per plugin; tests point it somewhere private.</summary>
    internal static string? DataRootOverride { get; set; }

    /// <summary>The user plugins folder (imports, pending updates, data of older versions); tests point it somewhere private.</summary>
    internal static string? PluginsRootOverride { get; set; }

    /// <summary>Largest total size an imported zip may expand to.</summary>
    internal static long MaxImportBytes { get; set; } = 200L * 1024 * 1024;

    /// <summary>Most files an imported zip may hold.</summary>
    internal static int MaxImportEntries { get; set; } = 5000;

    private static string DataRoot() => DataRootOverride ?? RomManagerConfiguration.GetPluginDataPath();

    private static string PluginsRoot() => PluginsRootOverride ?? RomManagerConfiguration.GetPluginsPath();

    /// <summary>
    /// <c>&lt;base&gt;/PluginData/&lt;id&gt;</c>: the plugin's settings, secrets and files.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="id"/> is not a valid plugin id (it would leave the data folder).</exception>
    public static string DataDirectory(string id)
    {
        if (!PluginIds.IsValid(id, out var reason)) throw new ArgumentException($"'{id}' is not a valid plugin name: {reason}", nameof(id));
        var root = Path.GetFullPath(DataRoot());
        var dir = Path.GetFullPath(Path.Combine(root, id));
        if (!DefaultPluginContext.IsInside(dir, root)) throw new ArgumentException($"'{id}' is not a valid plugin name", nameof(id));
        return dir;
    }

    /// <summary>
    /// Creates the plugin's data folder. Older versions kept it at <c>Plugins/&lt;id&gt;</c>, next to installed
    /// plugins (so re-importing a zip wiped it): such a folder is moved once, unless it holds DLLs (then it is a
    /// plugin, not data).
    /// </summary>
    private void PrepareDataDirectory(string id)
    {
        try
        {
            var dir = DataDirectory(id);
            if (!Directory.Exists(dir) && PluginsRoot() is { Length: > 0 } plugins)
            {
                var legacy = Path.Combine(plugins, id);
                if (Directory.Exists(legacy) && !FileUtils.PathComparer.Equals(Path.GetFullPath(legacy), dir)
                    && !Directory.EnumerateFiles(legacy, "*.dll", SearchOption.AllDirectories).Any())
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
                    Directory.Move(legacy, dir);
                    _logger.LogInformation("Moved the data of plugin {Name} from {Old} to {New}", id, legacy, dir);
                }
            }
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The plugin may still work without it.
            _logger.LogWarning("Plugin {Name}: cannot prepare its data folder: {Message}", id, ex.Message);
        }
    }

    private static string IdOf(IPlugin plugin) => plugin.GetType().GetCustomAttribute<PluginAttribute>()?.Name ?? plugin.PluginName;

    private static string SettingsFile(IPlugin plugin) => Path.Combine(DataDirectory(IdOf(plugin)), "settings.json");

    private static Dictionary<string, string> ReadStoredSettings(string file) =>
        File.Exists(file) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file)) ?? [] : [];

    /// <summary>Values of the plugin's settings (defaults where unset), stored in its data folder as settings.json.</summary>
    public static IReadOnlyDictionary<string, string> GetSettings(IPlugin plugin)
    {
        if (plugin is not IPluginSettings declared) return new Dictionary<string, string>();
        Dictionary<string, string> stored = [];
        try { stored = ReadStoredSettings(SettingsFile(plugin)); }
        catch (Exception ex) { AppLog.Warn($"[Plugins] {plugin.PluginName} settings: {ex.Message}"); }
        return declared.SettingDescriptors.ToDictionary(d => d.Key, d => stored.TryGetValue(d.Key, out var value)
            ? d.Kind == PluginSettingKind.Secret ? SecretProtector.Unprotect(value) : value
            : d.Default);
    }

    /// <summary>
    /// Saves the plugin's settings; keys it does not declare are dropped. A secret that cannot be decrypted here
    /// (saved by another user or machine) reads as empty: saving that empty value keeps the stored one.
    /// </summary>
    public static void SaveSettings(IPlugin plugin, IReadOnlyDictionary<string, string> values)
    {
        if (plugin is not IPluginSettings declared) return;
        var file = SettingsFile(plugin);
        Dictionary<string, string> stored = [];
        try { stored = ReadStoredSettings(file); }
        catch (Exception ex) when (ex is IOException or JsonException) { AppLog.Warn($"[Plugins] {plugin.PluginName} settings: {ex.Message}"); }

        // Secrets are encrypted for the current user (Windows) or kept in a file only the user can read.
        var keep = new Dictionary<string, string>();
        foreach (var d in declared.SettingDescriptors.Where(d => values.ContainsKey(d.Key)))
        {
            var value = values[d.Key];
            if (d.Kind != PluginSettingKind.Secret) keep[d.Key] = value;
            else if (value.Length == 0 && stored.TryGetValue(d.Key, out var old) && old.Length > 0 && !SecretProtector.TryUnprotect(old, out _))
                keep[d.Key] = old;
            else keep[d.Key] = SecretProtector.Protect(value);
        }
        var hasSecrets = declared.SettingDescriptors.Any(d => d.Kind == PluginSettingKind.Secret);
        SecretProtector.WriteFile(file, JsonSerializer.Serialize(keep, new JsonSerializerOptions { WriteIndented = true }), userOnly: hasSecrets);
    }

    // ── Import ──────────────────────────────────────────────────────────────

    /// <summary>Imports a plugin zip (see <see cref="ImportPluginAsync"/>) and returns its folder name.</summary>
    public async Task<string> ImportZipAsync(string zipPath, bool askForApproval = true) =>
        (await ImportPluginAsync(zipPath, askForApproval)).Name;

    /// <summary>
    /// Imports a plugin packed as a ZIP file into <c>Plugins/&lt;zip name&gt;/</c>. The zip is checked (size, entry
    /// count, no paths leaving the folder) and extracted to a temp folder first. When the plugin is not loaded, that
    /// folder replaces the old one at once and is loaded; when it is, it waits in <c>Plugins/.pending</c> and replaces
    /// it at the next start (<see cref="PluginImportResult.RestartRequired"/>). The plugin's data lives elsewhere
    /// (<see cref="DataDirectory"/>) and is kept.
    /// </summary>
    /// <exception cref="InvalidDataException">The zip is too big, holds a path outside the folder, or has no DLL.</exception>
    public async Task<PluginImportResult> ImportPluginAsync(string zipPath, bool askForApproval = true)
    {
        if (!File.Exists(zipPath))
            throw new FileNotFoundException($"Plugin zip not found: {zipPath}");
        var name = Path.GetFileNameWithoutExtension(zipPath).Trim();
        if (!PluginIds.IsValid(name, out var reason))
            throw new ArgumentException($"'{name}' cannot be a plugin folder name ({reason}); rename the zip", nameof(zipPath));
        var root = PluginsRoot();
        if (root.Length == 0) throw new InvalidOperationException("The plugins folder is not configured");
        root = Path.GetFullPath(root);
        Directory.CreateDirectory(root);

        // Under the plugins folder (same volume, so the moves below are renames), in a folder plugin scans skip.
        var staging = Path.Combine(root, ".staging", Guid.NewGuid().ToString("N"));
        try
        {
            ExtractSafely(zipPath, staging);
            if (!Directory.EnumerateFiles(staging, "*.dll", SearchOption.AllDirectories).Any())
                throw new InvalidDataException("The zip holds no plugin DLL");

            var dest = Path.Combine(root, name);
            bool restart;
            await _loadGate.WaitAsync();
            try
            {
                restart = IsFolderLoaded(dest);
                if (restart)
                {
                    var pending = Path.Combine(root, ".pending", name);
                    if (Directory.Exists(pending)) Directory.Delete(pending, recursive: true);
                    Directory.CreateDirectory(Path.GetDirectoryName(pending)!);
                    Directory.Move(staging, pending);
                }
                else
                {
                    ReplaceFolder(staging, dest, root);
                    ClearFailuresUnder(dest);
                }
            }
            finally
            {
                _loadGate.Release();
            }

            if (restart)
            {
                _logger.LogInformation("Plugin '{Name}' is loaded: the version from {Zip} is installed at the next start", name, zipPath);
                return new PluginImportResult(name, dest, RestartRequired: true);
            }
            _logger.LogInformation("Imported plugin '{Name}' from {Zip}", name, zipPath);
            await LoadAsync(root, null, askForApproval, bundled: false, onlyFolder: dest);
            return new PluginImportResult(name, dest, RestartRequired: false);
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    /// <summary>Extracts <paramref name="zipPath"/> into <paramref name="destination"/>, refusing zip bombs and paths that leave it.</summary>
    internal static void ExtractSafely(string zipPath, string destination)
    {
        destination = Path.GetFullPath(destination);
        Directory.CreateDirectory(destination);
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxImportEntries)
            throw new InvalidDataException($"The zip holds {archive.Entries.Count} files; plugins may have up to {MaxImportEntries}");
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.Length == 0) continue;
            var target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!DefaultPluginContext.IsInside(target, destination))
                throw new InvalidDataException($"The zip entry '{entry.FullName}' points outside the plugin folder");
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(target);
                continue;
            }
            total += entry.Length;
            if (total > MaxImportBytes)
                throw new InvalidDataException($"The zip expands to more than {MaxImportBytes / (1024 * 1024)} MB");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var source = entry.Open();
            using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            // The sizes in the zip's directory can lie: count what is really written.
            var buffer = new byte[81920];
            long written = 0;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                written += read;
                if (written > entry.Length || total - entry.Length + written > MaxImportBytes)
                    throw new InvalidDataException($"The zip entry '{entry.FullName}' is larger than it claims");
                file.Write(buffer, 0, read);
            }
        }
    }

    /// <summary>
    /// Puts <paramref name="source"/> in place of <paramref name="dest"/>: the old folder is moved aside first and
    /// put back when the swap fails, then deleted.
    /// </summary>
    private static void ReplaceFolder(string source, string dest, string root)
    {
        string? old = null;
        if (Directory.Exists(dest))
        {
            old = Path.Combine(root, ".staging", $"{Path.GetFileName(dest)}.old-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            Directory.Move(dest, old);
        }
        try
        {
            Directory.Move(source, dest);
        }
        catch
        {
            if (old is not null) Directory.Move(old, dest);
            throw;
        }
        if (old is not null) TryDeleteDirectory(old);
    }

    /// <summary>
    /// Installs plugin versions imported while the old one was loaded (<c>Plugins/.pending/&lt;name&gt;</c>); runs
    /// before plugins load. Ones whose plugin is loaded (a reload while the app runs) wait for the next start.
    /// </summary>
    private void InstallPendingUpdates(string root)
    {
        var pendingRoot = Path.Combine(root, ".pending");
        if (!Directory.Exists(pendingRoot)) return;
        foreach (var pending in Directory.EnumerateDirectories(pendingRoot))
        {
            var name = Path.GetFileName(pending);
            var dest = Path.Combine(root, name);
            if (!PluginIds.IsValid(name) || IsFolderLoaded(dest)) continue;
            try
            {
                ReplaceFolder(pending, dest, root);
                ClearFailuresUnder(dest);
                _logger.LogInformation("Installed the new version of plugin folder {Name}", name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Cannot install the new version of plugin folder {Name}: {Message}", name, ex.Message);
            }
        }
    }

    private bool IsFolderLoaded(string folder)
    {
        if (!Directory.Exists(folder)) return false;
        lock (_entries)
            if (_entries.Any(e => DefaultPluginContext.IsInside(e.DllPath, folder))) return true;
        return _loadedPaths.Any(p => DefaultPluginContext.IsInside(p, folder));
    }

    private void ClearFailuresUnder(string folder)
    {
        lock (_failures)
            foreach (var key in _failures.Where(f => DefaultPluginContext.IsInside(f.Value.DllPath, folder)).Select(f => f.Key).ToList())
                _failures.Remove(key);
    }

    private static void TryDeleteDirectory(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"[Plugins] Cannot delete {dir}: {ex.Message}");
        }
    }
}
