using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RomManagerShared.Base;
using RomManagerShared.Base.Database;
using RomManagerShared.Base.Library;
using System.Reflection;
using System.Runtime.Loader;

namespace RomManagerShared.Utils;

// ──────────────────────────────────────────────────────────────────────────────
// Plugin ids
// ──────────────────────────────────────────────────────────────────────────────

/// <summary>
/// A plugin's id is its <see cref="PluginAttribute.Name"/>: it names the plugin's data folder, settings and approval,
/// so it must be a plain folder name and unique among loaded plugins (compared ignoring case).
/// </summary>
public static class PluginIds
{
    public const int MaxLength = 64;

    /// <summary>How ids are compared: two plugins whose names differ only in case are the same plugin.</summary>
    public static StringComparer Comparer => StringComparer.OrdinalIgnoreCase;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static bool IsValid(string? id) => IsValid(id, out _);

    /// <summary>
    /// 1 to <see cref="MaxLength"/> ASCII letters, digits, spaces, dots, dashes and underscores; starts with a letter
    /// or digit, does not end with a dot or space, has no "..", and is not a reserved device name (CON, NUL…).
    /// </summary>
    public static bool IsValid(string? id, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(id)) reason = "it is empty";
        else if (id.Length > MaxLength) reason = $"it is longer than {MaxLength} characters";
        else if (!char.IsAsciiLetterOrDigit(id[0])) reason = "it must start with a letter or digit";
        else if (id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not (' ' or '.' or '-' or '_')))
            reason = "only letters, digits, spaces, dots, dashes and underscores are allowed";
        else if (id.EndsWith('.') || id.EndsWith(' ')) reason = "it must not end with a dot or space";
        else if (id.Contains("..", StringComparison.Ordinal)) reason = "it must not contain \"..\"";
        else if (ReservedNames.Contains(id.Split('.')[0].TrimEnd())) reason = "it is a reserved device name";
        return reason.Length == 0;
    }
}

// ──────────────────────────────────────────────────────────────────────────────
// Isolated load context — one per plugin DLL
// ──────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Loads a plugin and its own dependencies from the bytes that were hashed (<see cref="PluginFolderHash"/>), never
/// from a file that could change in between. Only the contract the host and plugin must agree on is shared with the
/// host; for everything else the plugin's own copy wins, and what it does not ship comes from the host (framework).
/// </summary>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;
    private readonly PluginFolderHash _hashes;

    public PluginLoadContext(string pluginPath, PluginFolderHash hashes)
        : base($"Plugin: {Path.GetFileNameWithoutExtension(pluginPath)}", isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(pluginPath);
        _hashes = hashes;
    }

    /// <summary>
    /// Assemblies whose types cross between host and plugin: a plugin's own copy would make its IPlugin, ILogger or
    /// Avalonia Control a different type from the host's. RomManagerShared stays shared for plugins built before the
    /// contract moved to RomManager.Abstractions (it forwards those types).
    /// </summary>
    internal static bool IsShared(AssemblyName assemblyName)
    {
        var name = assemblyName.Name;
        if (name is null) return false;
        return name is "RomManager.Abstractions" or "RomManagerShared"
            || name.StartsWith("Avalonia", StringComparison.Ordinal)
            || (name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal) && name.EndsWith(".Abstractions", StringComparison.Ordinal));
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (IsShared(assemblyName)) return null;
        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is not null ? LoadVerified(path, File.ReadAllBytes(path)) : null;
    }

    /// <summary>Loads <paramref name="bytes"/> (read from <paramref name="path"/>) after checking them against the hashes.</summary>
    internal Assembly LoadVerified(string path, byte[] bytes)
    {
        if (!_hashes.Matches(path, bytes))
            throw new FileLoadException($"{Path.GetFileName(path)} changed after the plugin was checked; reload plugins to check it again", path);
        byte[]? symbols = null;
        try
        {
            var pdb = Path.ChangeExtension(path, ".pdb");
            if (File.Exists(pdb)) symbols = File.ReadAllBytes(pdb);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* symbols are optional */ }
        using var assembly = new MemoryStream(bytes, writable: false);
        if (symbols is null) return LoadFromStream(assembly);
        using var pdbStream = new MemoryStream(symbols, writable: false);
        return LoadFromStream(assembly, pdbStream);
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is not null ? LoadUnmanagedDllFromPath(path) : base.LoadUnmanagedDll(unmanagedDllName);
    }
}

// ──────────────────────────────────────────────────────────────────────────────
// Default IPluginContext implementation
// ──────────────────────────────────────────────────────────────────────────────

internal sealed class DefaultPluginContext : IPluginContext, IDisposable
{
    private readonly IServiceScope _scope;
    private readonly IPluginHost? _host;
    private readonly string _pluginName;
    // Copies handed to the plugin → the library's roms they were made from.
    private readonly Dictionary<Rom, Rom> _originals = new(ReferenceEqualityComparer.Instance);
    // Files the user picked in PickSaveFileAsync: writable without the FileSystem permission.
    private readonly HashSet<string> _picked = new(FileUtils.PathComparer);
    private readonly List<MetadataChange> _changes = [];
    // One metadata write at a time: the scope's DbContext is not thread-safe and plugins may write in parallel.
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public DefaultPluginContext(
        IServiceProvider rootProvider,
        ILogger logger,
        string pluginName,
        IEnumerable<PluginPermission> granted,
        string pluginDataDirectory,
        string configFilePath,
        IReadOnlyList<Rom> selectedRoms,
        IPluginHost? host,
        IReadOnlyDictionary<string, string>? settings = null,
        IProgress<double>? progress = null,
        ConsoleDescriptor? console = null)
    {
        ConsoleId = console?.Id ?? "";
        ConsoleName = console?.DisplayName ?? "";
        _scope = rootProvider.CreateScope();
        _pluginName = pluginName;
        Settings = settings ?? new Dictionary<string, string>();
        GrantedPermissions = granted.ToHashSet();
        Services = new PermissionFilteredServiceProvider(_scope.ServiceProvider, GrantedPermissions);
        Logger = logger;
        PluginDataDirectory = pluginDataDirectory;
        ConfigFilePath = configFilePath;
        _host = host;
        Progress = progress ?? new Progress<double>();
        var copies = new List<Rom>(selectedRoms.Count);
        foreach (var rom in selectedRoms)
        {
            var copy = RomSnapshot.Deserialize(RomSnapshot.Serialize([rom])).FirstOrDefault() ?? rom;
            _originals[copy] = rom;
            copies.Add(copy);
        }
        SelectedRoms = copies;
    }

    /// <summary>Metadata written during this run, oldest first (for undo). A snapshot.</summary>
    public IReadOnlyList<MetadataChange> Changes
    {
        get { lock (_changes) return [.. _changes]; }
    }

    public IServiceProvider Services { get; }
    public ILogger Logger { get; }
    public string PluginDataDirectory { get; }
    public string ConfigFilePath { get; }
    public IReadOnlyList<Rom> SelectedRoms { get; }
    public IReadOnlySet<PluginPermission> GrantedPermissions { get; }
    public IReadOnlyDictionary<string, string> Settings { get; }
    public IProgress<double> Progress { get; }
    public string ConsoleId { get; }
    public string ConsoleName { get; }

    public Task ShowPluginUIAsync(object avaloniaControl, string title)
        => _host?.ShowUIAsync(avaloniaControl, title) ?? Task.CompletedTask;

    public Task ShowMessageAsync(string title, string message)
        => _host?.ShowMessageAsync(title, message) ?? Task.CompletedTask;

    public Task ShowTableAsync(string title, IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string>> rows)
        => _host?.ShowTableAsync(title, columns, rows) ?? Task.CompletedTask;

    public Task<bool> ConfirmAsync(string title, string message, string? confirmText = null)
        => _host?.ConfirmAsync(title, message, confirmText) ?? Task.FromResult(false);

    public async Task<string?> PickSaveFileAsync(string title, string suggestedName, string extension)
    {
        if (_host is null) return null;
        var path = await _host.PickSaveFileAsync(title, suggestedName, extension.TrimStart('.'));
        if (path is not null) lock (_picked) _picked.Add(Path.GetFullPath(path));
        return path;
    }

    public void OpenInBrowser(Uri url)
    {
        if (!url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("Only http and https addresses can be opened", nameof(url));
        _host?.OpenInBrowser(url);
    }

    public async Task UpdateMetadataAsync(Rom rom, RomMetadata metadata, CancellationToken cancellationToken = default)
    {
        Demand(PluginPermission.LibraryMetadata);
        if (metadata.IsEmpty) return;
        var target = _originals.GetValueOrDefault(rom, rom);
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            var before = RomFields.Capture(target);
            var store = new MetadataOverrideStore(_scope.ServiceProvider.GetRequiredService<AppDbContext>());
            var (old, now) = await store.SetAsync(target, metadata, _pluginName, PluginManager.CoversDirectory(), cancellationToken);
            // Recorded as soon as it is stored: a run that fails or is cancelled later can still undo it.
            lock (_changes) _changes.Add(new MetadataChange(target, before, old, now));
            if (!ReferenceEquals(target, rom)) MetadataOverrideStore.Apply(rom, now);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private void Demand(PluginPermission permission)
    {
        if (!GrantedPermissions.Contains(permission))
            throw new PluginPermissionException(_pluginName, permission);
    }

    public HttpClient CreateHttpClient()
    {
        Demand(PluginPermission.Network);
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"RomManager-Plugin/{PluginApi.Version}.{PluginApi.Minor}");
        return client;
    }

    public Stream OpenFile(string path, FileMode mode, FileAccess access)
    {
        var full = Path.GetFullPath(path, PluginDataDirectory);
        bool picked;
        lock (_picked) picked = _picked.Contains(full);
        if (!IsInside(full, PluginDataDirectory) && !picked) Demand(PluginPermission.FileSystem);
        if (access != FileAccess.Read) Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        return new FileStream(full, mode, access, access == FileAccess.Read ? FileShare.Read : FileShare.None);
    }

    public System.Diagnostics.Process? StartProcess(System.Diagnostics.ProcessStartInfo startInfo)
    {
        Demand(PluginPermission.ExternalProcess);
        return System.Diagnostics.Process.Start(startInfo);
    }

    internal static bool IsInside(string fullPath, string folder)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(fullPath).StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    public void Dispose()
    {
        _scope.Dispose();
        _writeGate.Dispose();
    }
}

// ──────────────────────────────────────────────────────────────────────────────
// Services handed to plugins
// ──────────────────────────────────────────────────────────────────────────────

/// <summary>
/// The app services a plugin can resolve, as an allow-list: logging always; database services (EF contexts and
/// <c>RomManagerShared.Base.Database</c>) with Database; <c>IHttpClientFactory</c> with Network. Everything else,
/// in particular <see cref="IServiceProvider"/>, <see cref="IServiceScopeFactory"/> and <see cref="PluginManager"/>
/// (which would hand out everything), resolves to null (an empty sequence for <c>IEnumerable&lt;T&gt;</c>).
/// </summary>
internal sealed class PermissionFilteredServiceProvider(IServiceProvider inner, IReadOnlySet<PluginPermission> granted)
    : IServiceProvider
{
    public object? GetService(Type serviceType)
    {
        if (IsAllowed(serviceType, granted)) return inner.GetService(serviceType);
        return IsEnumerable(serviceType, out var element) ? Array.CreateInstance(element, 0) : null;
    }

    private static bool IsEnumerable(Type type, out Type element)
    {
        element = type;
        if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(IEnumerable<>)) return false;
        element = type.GetGenericArguments()[0];
        return true;
    }

    internal static bool IsAllowed(Type serviceType, IReadOnlySet<PluginPermission> granted)
    {
        IsEnumerable(serviceType, out var type);
        if (IsNeverExposed(type)) return false;
        if (type == typeof(ILoggerFactory) || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ILogger<>)))
            return true;
        return RequiredPermission(type) is { } needed && granted.Contains(needed);
    }

    // Each of these resolves any other service, so exposing one would undo the whole list.
    private static bool IsNeverExposed(Type type) =>
        type == typeof(IServiceProvider)
        || type == typeof(IServiceScopeFactory)
        || type == typeof(IServiceScope)
        || typeof(IServiceProvider).IsAssignableFrom(type)
        || type == typeof(PluginManager)
        || type.FullName is "Microsoft.Extensions.DependencyInjection.IServiceProviderIsService"
            or "Microsoft.Extensions.DependencyInjection.IServiceProviderIsKeyedService";

    /// <summary>The permission a service needs; null when no permission makes it available.</summary>
    internal static PluginPermission? RequiredPermission(Type type)
    {
        if (IsEnumerable(type, out var element)) type = element;
        if (IsNeverExposed(type)) return null;
        if (typeof(Microsoft.EntityFrameworkCore.DbContext).IsAssignableFrom(type)
            || type.Namespace?.StartsWith("RomManagerShared.Base.Database", StringComparison.Ordinal) == true
            || type.Namespace?.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) == true)
            return PluginPermission.Database;
        if (type.FullName == "System.Net.Http.IHttpClientFactory")
            return PluginPermission.Network;
        return null;
    }
}

// ──────────────────────────────────────────────────────────────────────────────
// A plugin run that stopped part-way
// ──────────────────────────────────────────────────────────────────────────────

/// <summary>Metadata a plugin run saved before it failed or was cancelled; still undoable.</summary>
public interface IPluginRunChanges
{
    string PluginId { get; }
    IReadOnlyList<MetadataChange> Changes { get; }
}

/// <summary>
/// A plugin option threw after saving some metadata. <see cref="Exception.InnerException"/> is what it threw;
/// <see cref="Changes"/> can be passed to <see cref="PluginManager.UndoMetadataAsync"/>.
/// </summary>
public sealed class PluginRunException(string pluginId, IReadOnlyList<MetadataChange> changes, Exception inner)
    : Exception(inner.Message, inner), IPluginRunChanges
{
    public string PluginId { get; } = pluginId;
    public IReadOnlyList<MetadataChange> Changes { get; } = changes;
}

/// <summary>
/// A plugin option was cancelled after saving some metadata (still an <see cref="OperationCanceledException"/>, so
/// the operation shows as cancelled). <see cref="Changes"/> can be passed to <see cref="PluginManager.UndoMetadataAsync"/>.
/// </summary>
public sealed class PluginRunCanceledException(string pluginId, IReadOnlyList<MetadataChange> changes, OperationCanceledException inner)
    : OperationCanceledException(inner.Message, inner, inner.CancellationToken), IPluginRunChanges
{
    public string PluginId { get; } = pluginId;
    public IReadOnlyList<MetadataChange> Changes { get; } = changes;
}
