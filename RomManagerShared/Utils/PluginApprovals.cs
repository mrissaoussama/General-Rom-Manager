using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RomManagerShared.Base;

namespace RomManagerShared.Utils;

/// <summary>
/// What the user is asked to approve before a plugin's code runs. <see cref="Sha256"/> covers the plugin's whole
/// folder (every DLL and deps.json, see <see cref="PluginFolderHash"/>), not just the main DLL.
/// </summary>
public sealed record PluginApprovalRequest(
    string Name, string Version, string? Author, string? Description,
    IReadOnlyList<PluginPermission> Permissions, string DllPath, string Sha256)
{
    public static string HashFile(string path)
    {
        using var stream = FileUtils.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}

/// <summary>
/// The SHA-256 of every file that makes up a plugin: the DLLs and deps.json files in its folder (and sub-folders,
/// for a plugin in a folder of its own). Approvals pin <see cref="Combined"/>; the load context checks each
/// dependency's bytes against <see cref="Files"/> as it loads it, so a DLL swapped after the check is refused.
/// </summary>
public sealed class PluginFolderHash
{
    private PluginFolderHash(string folder, string combined, IReadOnlyDictionary<string, string> files)
    {
        Folder = folder;
        Combined = combined;
        Files = files;
    }

    public string Folder { get; }

    /// <summary>One hash over the relative paths and hashes of all files, in ordinal order.</summary>
    public string Combined { get; }

    /// <summary>Full path → SHA-256 (hex).</summary>
    public IReadOnlyDictionary<string, string> Files { get; }

    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    /// <param name="folder">The plugin's folder.</param>
    /// <param name="recursive">Include sub-folders (a plugin in a folder of its own).</param>
    /// <param name="mainDll">The plugin's DLL, already read into <paramref name="mainBytes"/>: hashed from those bytes.</param>
    public static PluginFolderHash Compute(string folder, bool recursive, string mainDll, byte[] mainBytes)
    {
        folder = Path.GetFullPath(folder);
        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var paths = Directory.EnumerateFiles(folder, "*.dll", option)
            .Concat(Directory.EnumerateFiles(folder, "*.deps.json", option))
            .Select(Path.GetFullPath)
            .Append(Path.GetFullPath(mainDll))
            .Distinct(FileUtils.PathComparer)
            .ToList();
        var files = new Dictionary<string, string>(FileUtils.PathComparer);
        foreach (var path in paths)
        {
            files[path] = FileUtils.PathComparer.Equals(path, Path.GetFullPath(mainDll))
                ? Hash(mainBytes)
                : PluginApprovalRequest.HashFile(path);
        }
        var lines = new StringBuilder();
        foreach (var (rel, hash) in files
                     .Select(f => (Rel: Path.GetRelativePath(folder, f.Key).Replace('\\', '/'), f.Value))
                     .OrderBy(f => f.Rel, StringComparer.Ordinal))
            lines.Append(rel).Append('\0').Append(hash).Append('\n');
        return new PluginFolderHash(folder, Hash(Encoding.UTF8.GetBytes(lines.ToString())), files);
    }

    /// <summary>
    /// True when <paramref name="bytes"/> are what was hashed for <paramref name="path"/>. A file in the plugin's
    /// folder that was not there when it was hashed does not match either.
    /// </summary>
    public bool Matches(string path, byte[] bytes)
    {
        var full = Path.GetFullPath(path);
        if (Files.TryGetValue(full, out var expected)) return expected.Equals(Hash(bytes), StringComparison.OrdinalIgnoreCase);
        return !DefaultPluginContext.IsInside(full, Folder);
    }
}

/// <summary>
/// Plugins the user approved, pinned to the plugin folder's SHA-256 and the permissions shown at the time.
/// A changed DLL (the plugin's or a dependency's) or a new permission needs approval again.
/// </summary>
public sealed class PluginApprovalStore(string path)
{
    private sealed record Entry(string Name, string Version, string Sha256, List<PluginPermission> Permissions);

    private readonly object _lock = new();
    private List<Entry>? _entries;

    public string Path { get; } = path;

    public bool IsApproved(PluginApprovalRequest request)
    {
        lock (_lock)
            return Load().Any(e => e.Name == request.Name
                && e.Sha256.Equals(request.Sha256, StringComparison.OrdinalIgnoreCase)
                && e.Permissions.Order().SequenceEqual(request.Permissions.Distinct().Order()));
    }

    public void Approve(PluginApprovalRequest request)
    {
        lock (_lock)
        {
            var entries = Load();
            entries.RemoveAll(e => e.Name == request.Name);
            entries.Add(new Entry(request.Name, request.Version, request.Sha256, [.. request.Permissions.Distinct()]));
            Save(entries);
        }
    }

    public void Revoke(string name)
    {
        lock (_lock)
        {
            var entries = Load();
            if (entries.RemoveAll(e => e.Name == name) > 0) Save(entries);
        }
    }

    /// <summary>
    /// Moves approvals kept at <paramref name="legacyPath"/> (older versions stored them in the plugins folder,
    /// where a plugin could drop its own) to <see cref="Path"/>, once.
    /// </summary>
    public void MigrateFrom(string legacyPath)
    {
        try
        {
            if (string.IsNullOrEmpty(legacyPath) || File.Exists(Path) || !File.Exists(legacyPath)) return;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
            File.Move(legacyPath, Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"[Plugins] Cannot move {legacyPath} to {Path}: {ex.Message}");
        }
    }

    private List<Entry> Load()
    {
        if (_entries is not null) return _entries;
        try
        {
            _entries = File.Exists(Path)
                ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(Path)) ?? []
                : [];
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[Plugins] Cannot read {Path}: {ex.Message}");
            _entries = [];
        }
        return _entries;
    }

    // Written to a temp file and moved over the old one: a crash never leaves half a file (which would read as
    // "nothing approved").
    private void Save(List<Entry> entries)
    {
        _entries = entries;
        SecretProtector.WriteFile(Path, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }), userOnly: false);
    }
}
