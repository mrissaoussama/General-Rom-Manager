using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RomManagerShared.Base;
using RomManagerShared.Base.Database;
using RomManagerShared.Base.Library;
using RomManagerShared.Configuration;
using System.Reflection;
using System.Runtime.Loader;

namespace RomManagerShared.Utils;

// ──────────────────────────────────────────────────────────────────────────────
// PluginEntry — pairs a plugin instance with its isolated load context
// ──────────────────────────────────────────────────────────────────────────────

/// <param name="Id">The plugin's <see cref="PluginAttribute.Name"/> (equal to its <see cref="IPlugin.PluginName"/>).</param>
public sealed record PluginEntry(IPlugin Plugin, WeakReference<AssemblyLoadContext> LoadContext, string DllPath, bool Bundled = false,
    string Id = "");

// ──────────────────────────────────────────────────────────────────────────────
// PluginManager
// ──────────────────────────────────────────────────────────────────────────────

/// <summary>A plugin DLL (or one plugin in it) that was not loaded, and why.</summary>
public sealed record PluginLoadFailure(string DllPath, string? PluginName, string Reason);

/// <summary>A plugin zip that was imported: its folder, and whether the app must restart to use it.</summary>
/// <param name="RestartRequired">The plugin was loaded when it was imported: the new version is installed at the next start.</param>
public sealed record PluginImportResult(string Name, string Folder, bool RestartRequired);

/// <summary>
/// Loads plugins (each DLL in its own collectible <see cref="AssemblyLoadContext"/>), runs their options and hooks,
/// and keeps their settings. User plugins live in <c>&lt;base&gt;/Plugins</c> (one folder each), their data in
/// <c>&lt;base&gt;/PluginData/&lt;id&gt;</c>.
/// </summary>
public sealed partial class PluginManager : IAsyncDisposable
{
    private readonly List<PluginEntry> _entries = [];
    // Keyed by "<full dll path>|<plugin name>"; a DLL's entries are replaced each time it is tried again.
    private readonly Dictionary<string, PluginLoadFailure> _failures = new(FileUtils.PathComparer);
    private readonly HashSet<string> _loadedPaths = new(FileUtils.PathComparer);
    // SHA-256 of DLLs that hold no plugin (dependencies dropped loose in the folder): not loaded again until they change.
    private readonly HashSet<string> _notPlugins = new(StringComparer.OrdinalIgnoreCase);
    // Startup loads plugins in the background while Settings can import or reload; one load at a time.
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private PluginApprovalStore? _approvals;
    private readonly IServiceProvider _rootServices;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<PluginManager> _logger;

    /// <summary>The app's dialogs for plugins (messages, tables, save pickers, browser); null shows nothing.</summary>
    public IPluginHost? Host { get; set; }

    /// <summary>Whether a loaded plugin is switched on (Settings → Plugins); hooks skip the others. All when null.</summary>
    public Func<IPlugin, bool>? IsEnabled { get; set; }

    /// <summary>
    /// Asks the user to approve a plugin that is new, changed, or asks for different permissions.
    /// Only consulted when loading with <c>askForApproval</c>; otherwise unapproved plugins are skipped.
    /// </summary>
    public Func<PluginApprovalRequest, Task<bool>>? ApprovalCallback { get; set; }

    /// <summary>How long a hook (<see cref="ILibraryHooks"/>) may take before the app stops waiting for it.</summary>
    public TimeSpan HookTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Approvals, kept in the base folder (<c>plugin-approvals.json</c>), not in the plugins folder where a plugin
    /// could drop its own. Older versions' <c>Plugins/approvals.json</c> is moved there once.
    /// </summary>
    public PluginApprovalStore Approvals
    {
        get
        {
            if (_approvals is not null) return _approvals;
            var store = new PluginApprovalStore(Path.Combine(RomManagerConfiguration.GetBaseFolderPath(), "plugin-approvals.json"));
            var plugins = PluginsRoot();
            if (plugins.Length > 0) store.MigrateFrom(Path.Combine(plugins, "approvals.json"));
            return _approvals = store;
        }
        set => _approvals = value;
    }

    /// <summary>Returns a snapshot of currently loaded plugins.</summary>
    public IReadOnlyList<IPlugin> Plugins
    {
        get { lock (_entries) return _entries.Select(e => e.Plugin).ToList(); }
    }

    private List<PluginEntry> Entries()
    {
        lock (_entries) return [.. _entries];
    }

    private PluginEntry? FindEntry(string id)
    {
        lock (_entries) return _entries.FirstOrDefault(e => PluginIds.Comparer.Equals(e.Id, id));
    }

    /// <summary>Plugins found in the plugins folder that are not loaded, with the reason (shown in Settings → Plugins).</summary>
    public IReadOnlyList<PluginLoadFailure> Failures
    {
        get { lock (_failures) return [.. _failures.Values.OrderBy(f => f.DllPath, FileUtils.PathComparer)]; }
    }

    private void Fail(string dllPath, string? pluginName, string reason)
    {
        lock (_failures) _failures[$"{Path.GetFullPath(dllPath)}|{pluginName}"] = new PluginLoadFailure(dllPath, pluginName, reason);
    }

    private void ClearFailures(string dllPath)
    {
        var prefix = Path.GetFullPath(dllPath) + "|";
        lock (_failures)
            foreach (var key in _failures.Keys.Where(k => k.StartsWith(prefix, FileUtils.PathComparison)).ToList())
                _failures.Remove(key);
    }

    public PluginManager(IServiceProvider rootServices, ILoggerFactory loggerFactory)
    {
        _rootServices = rootServices;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<PluginManager>();
    }

    // ── Loading ───────────────────────────────────────────────────────────

    /// <summary>
    /// Loads the plugins in <paramref name="pluginDirectory"/>: DLLs directly in it, and one plugin per sub-folder
    /// (imported zips extract to <c>Plugins/&lt;name&gt;/</c>). Any class decorated with <see cref="PluginAttribute"/>
    /// that implements <see cref="IPlugin"/> is loaded; DLLs already loaded are skipped. Plugin updates staged by
    /// <see cref="ImportPluginAsync"/> while the old version was loaded are installed first.
    /// </summary>
    public async Task LoadPluginsAsync(string pluginDirectory, IReadOnlyList<Rom>? selectedRoms = null,
        bool askForApproval = false) => await LoadAsync(pluginDirectory, selectedRoms, askForApproval, bundled: false);

    /// <summary>
    /// Loads the plugins that ship with the app (<c>&lt;app&gt;/BuiltInPlugins</c>). They are trusted like the app
    /// itself: no approval prompt. Plugins the user adds go through <see cref="LoadPluginsAsync"/>; load these first,
    /// so a user plugin cannot take a bundled plugin's name.
    /// </summary>
    public Task LoadBundledPluginsAsync(string directory) => LoadAsync(directory, null, askForApproval: false, bundled: true);

    /// <summary>True for a plugin that ships with the app.</summary>
    public bool IsBundled(IPlugin plugin)
    {
        lock (_entries) return _entries.Any(e => ReferenceEquals(e.Plugin, plugin) && e.Bundled);
    }

    /// <summary>A plugin's folder and the DLLs in it that may hold plugins.</summary>
    /// <param name="Recursive">The folder is the plugin's own (its sub-folders are part of it).</param>
    internal sealed record PluginUnit(string Folder, bool Recursive, IReadOnlyList<string> Candidates);

    /// <summary>
    /// The plugins in <paramref name="root"/>: its loose DLLs as one unit, then each sub-folder. Folders starting with
    /// a dot (<c>.pending</c>, <c>.staging</c>) are skipped. When a unit has <c>&lt;name&gt;.deps.json</c> files, only
    /// those DLLs are probed: the others are their dependencies.
    /// </summary>
    internal static IEnumerable<PluginUnit> PluginUnits(string root)
    {
        var loose = Directory.EnumerateFiles(root, "*.dll", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal).ToList();
        if (loose.Count > 0) yield return new PluginUnit(root, false, MainAssemblies(loose));
        foreach (var folder in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            if (Path.GetFileName(folder).StartsWith('.')) continue;
            var dlls = Directory.EnumerateFiles(folder, "*.dll", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
            if (dlls.Count > 0) yield return new PluginUnit(folder, true, MainAssemblies(dlls));
        }
    }

    private static List<string> MainAssemblies(List<string> dlls)
    {
        var withDeps = dlls.Where(d => File.Exists(Path.ChangeExtension(d, ".deps.json"))).ToList();
        return withDeps.Count > 0 ? withDeps : dlls;
    }

    private async Task LoadAsync(string pluginDirectory, IReadOnlyList<Rom>? selectedRoms, bool askForApproval, bool bundled,
        string? onlyFolder = null)
    {
        if (!Directory.Exists(pluginDirectory))
        {
            // Auto-create the directory so subsequent runs find it.
            try { Directory.CreateDirectory(pluginDirectory); }
            catch { /* ignore permission errors */ }
            return;
        }

        await _loadGate.WaitAsync();
        try
        {
            if (!bundled && onlyFolder is null) InstallPendingUpdates(pluginDirectory);
            foreach (var unit in PluginUnits(pluginDirectory).ToList())
            {
                if (onlyFolder is not null && !FileUtils.PathComparer.Equals(Path.GetFullPath(unit.Folder), Path.GetFullPath(onlyFolder))) continue;
                foreach (var dll in unit.Candidates)
                {
                    if (_loadedPaths.Contains(Path.GetFullPath(dll))) continue;
                    await TryLoadPluginDllAsync(dll, unit, selectedRoms ?? [], askForApproval, bundled);
                }
            }
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>True when <paramref name="major"/>.<paramref name="minor"/> plugins load: same major, minor no newer than the app's.</summary>
    public static bool IsApiCompatible(int major, int minor) =>
        major == PluginApi.Version && minor >= 0 && minor <= PluginApi.Minor;

    private async Task TryLoadPluginDllAsync(string dllPath, PluginUnit unit, IReadOnlyList<Rom> selectedRoms, bool askForApproval, bool bundled)
    {
        ClearFailures(dllPath);
        byte[] bytes;
        try { bytes = File.ReadAllBytes(dllPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail(dllPath, null, $"cannot be read: {ex.Message}");
            return;
        }
        var fileHash = PluginFolderHash.Hash(bytes);
        if (_notPlugins.Contains(fileHash)) return;

        PluginLoadContext? loadContext = null;
        try
        {
            // Hashed from the bytes that are loaded; dependencies are checked against the same hashes as they load.
            var hashes = PluginFolderHash.Compute(unit.Folder, unit.Recursive, dllPath, bytes);
            loadContext = new PluginLoadContext(dllPath, hashes);
            var assembly = loadContext.LoadVerified(dllPath, bytes);

            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                throw new FileLoadException(ex.LoaderExceptions.FirstOrDefault(e => e is not null)?.Message ?? ex.Message, dllPath, ex);
            }
            var pluginTypes = types
                .Where(t => !t.IsAbstract
                         && !t.IsInterface
                         && typeof(IPlugin).IsAssignableFrom(t)
                         && t.GetCustomAttribute<PluginAttribute>() is not null)
                .ToList();

            if (pluginTypes.Count == 0)
            {
                _logger.LogDebug("No [Plugin] types found in {DLL}", Path.GetFileName(dllPath));
                _notPlugins.Add(fileHash);
                loadContext.Unload();
                return;
            }

            var api = assembly.GetCustomAttribute<PluginApiVersionAttribute>();
            if (api is null || !IsApiCompatible(api.Version, api.Minor))
            {
                var found = api is null ? "(none)" : $"{api.Version}.{api.Minor}";
                var expected = $"{PluginApi.Version}.{PluginApi.Minor}";
                _logger.LogWarning("Skipped plugin {DLL}: built for plugin API {Found}, this app loads {Major}.0 to {Expected}. Add [assembly: PluginApiVersion(PluginApi.Version, PluginApi.Minor)] and rebuild.",
                    Path.GetFileName(dllPath), found, PluginApi.Version, expected);
                Fail(dllPath, null, $"built for plugin API {found}; this version of RomManager loads API {PluginApi.Version}.0 to {expected}");
                loadContext.Unload();
                return;
            }

            int loaded = 0;
            foreach (var type in pluginTypes)
            {
                var attr = type.GetCustomAttribute<PluginAttribute>()!;
                if (!CheckIdentity(attr, type, dllPath)) continue;
                var request = new PluginApprovalRequest(attr.Name, attr.Version, attr.Author, attr.Description,
                    attr.Permissions, dllPath, hashes.Combined);
                if (!bundled && !await IsApprovedAsync(request, askForApproval)) continue;
                if (await TryInstantiateAndInitAsync(type, attr, loadContext, dllPath, selectedRoms, bundled)) loaded++;
            }
            if (loaded == 0) loadContext.Unload();
            else _loadedPaths.Add(Path.GetFullPath(dllPath));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load plugin DLL: {DLL}", dllPath);
            Fail(dllPath, null, $"cannot be loaded: {ex.Message}");
            loadContext?.Unload();
        }
    }

    private async Task<bool> IsApprovedAsync(PluginApprovalRequest request, bool askForApproval)
    {
        if (Approvals.IsApproved(request)) return true;
        if (askForApproval && ApprovalCallback is not null && await ApprovalCallback(request))
        {
            Approvals.Approve(request);
            return true;
        }
        _logger.LogWarning("Plugin {Name} {Version} is not approved; approve it from Settings → Plugins → Reload.",
            request.Name, request.Version);
        Fail(request.DllPath, request.Name, "not approved (Reload asks for approval)");
        return false;
    }

    /// <summary>
    /// The plugin's id is valid and not taken. One plugin per id: settings, secrets, data and approvals are keyed by
    /// it, so a user plugin must not get a bundled plugin's (bundled plugins load first).
    /// </summary>
    private bool CheckIdentity(PluginAttribute attr, Type type, string dllPath)
    {
        if (!PluginIds.IsValid(attr.Name, out var invalid))
        {
            _logger.LogWarning("Plugin {Type} in {DLL} has an invalid name '{Name}': {Reason}", type.FullName, Path.GetFileName(dllPath), attr.Name, invalid);
            Fail(dllPath, attr.Name, $"has an invalid name: {invalid}");
            return false;
        }
        if (FindEntry(attr.Name) is { } existing)
        {
            _logger.LogWarning("Plugin {Name} in {DLL} not loaded: a plugin with that name is already loaded from {Other}",
                attr.Name, dllPath, existing.DllPath);
            Fail(dllPath, attr.Name, $"a plugin named '{existing.Id}' is already loaded ({existing.DllPath})");
            return false;
        }
        return true;
    }

    private async Task<bool> TryInstantiateAndInitAsync(
        Type type,
        PluginAttribute attr,
        PluginLoadContext loadContext,
        string dllPath,
        IReadOnlyList<Rom> selectedRoms,
        bool bundled)
    {
        IPlugin plugin;
        try
        {
            plugin = (IPlugin)Activator.CreateInstance(type)!;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create plugin type: {Type}", type.FullName);
            Fail(dllPath, attr.Name, $"failed to start: {ex.GetBaseException().Message}");
            return false;
        }
        return await StartAsync(plugin, attr, loadContext, dllPath, selectedRoms, bundled);
    }

    /// <summary>
    /// Adds a plugin object that is already created (tests): the same checks and start-up as a plugin loaded from
    /// <paramref name="dllPath"/>, without approval.
    /// </summary>
    internal async Task<bool> AddAsync(IPlugin plugin, bool bundled = true, string? dllPath = null)
    {
        var type = plugin.GetType();
        var attr = type.GetCustomAttribute<PluginAttribute>() ?? throw new ArgumentException($"{type.FullName} has no [Plugin] attribute", nameof(plugin));
        dllPath ??= Path.Combine(AppContext.BaseDirectory, type.FullName + ".dll");
        await _loadGate.WaitAsync();
        try
        {
            ClearFailures(dllPath);
            if (CheckIdentity(attr, type, dllPath))
                return await StartAsync(plugin, attr, AssemblyLoadContext.GetLoadContext(type.Assembly) ?? AssemblyLoadContext.Default, dllPath, [], bundled);
        }
        finally
        {
            _loadGate.Release();
        }
        await DisposeQuietlyAsync(plugin);
        return false;
    }

    private async Task<bool> StartAsync(IPlugin plugin, PluginAttribute attr, AssemblyLoadContext loadContext, string dllPath,
        IReadOnlyList<Rom> selectedRoms, bool bundled)
    {
        var type = plugin.GetType();
        try
        {
            if (!string.Equals(plugin.PluginName, attr.Name, StringComparison.Ordinal))
            {
                _logger.LogWarning("Plugin {Type}: PluginName '{Instance}' differs from [Plugin(\"{Name}\")]; not loaded.",
                    type.FullName, plugin.PluginName, attr.Name);
                Fail(dllPath, attr.Name, $"its PluginName '{plugin.PluginName}' differs from its [Plugin] name '{attr.Name}'");
                await DisposeQuietlyAsync(plugin);
                return false;
            }
            var undeclared = plugin.RequiredPermissions.Except(attr.Permissions).ToList();
            if (undeclared.Count > 0)
            {
                _logger.LogWarning("Plugin {Name} asks for {Permissions} at runtime but does not declare them in [Plugin(Permissions = ...)]; not loaded.",
                    attr.Name, string.Join(", ", undeclared));
                Fail(dllPath, attr.Name, $"asks for permissions it does not declare: {string.Join(", ", undeclared)}");
                await DisposeQuietlyAsync(plugin);
                return false;
            }

            PrepareDataDirectory(attr.Name);

            // The context is valid during InitializeAsync only (PluginApi 1.1): plugins keep what it gave them.
            using (var context = CreateContext(attr.Name, plugin, selectedRoms))
                await plugin.InitializeAsync(context);

            lock (_entries) _entries.Add(new PluginEntry(plugin, new WeakReference<AssemblyLoadContext>(loadContext), dllPath, bundled, attr.Name));
            _logger.LogInformation("Loaded plugin: {Name} v{Version}", plugin.PluginName, plugin.PluginVersion);
            var known = ConsoleModules.Descriptors.SelectMany(d => new[] { d.Id, d.DisplayName }).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var console in plugin.SupportedConsoles.Where(c => !known.Contains(c)))
                _logger.LogWarning("Plugin {Name} lists console '{Console}', which is not one of: {Known}",
                    plugin.PluginName, console, string.Join(", ", ConsoleModules.Descriptors.Select(d => d.Id)));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialise plugin type: {Type}", type.FullName);
            Fail(dllPath, attr.Name, $"failed to start: {ex.Message}");
            await DisposeQuietlyAsync(plugin);
            return false;
        }
    }

    private async Task DisposeQuietlyAsync(IPlugin plugin)
    {
        try { await plugin.DisposeAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Plugin {Type} failed to dispose", plugin.GetType().FullName); }
    }

    // ── Execution ──────────────────────────────────────────────────────────

    /// <summary>
    /// Executes the option at <paramref name="optionIndex"/> on the plugin identified
    /// by <paramref name="pluginName"/> (its id).
    /// </summary>
    /// <returns>The metadata the option changed, for <see cref="UndoMetadataAsync"/>.</returns>
    /// <exception cref="PluginRunException">The option failed after changing metadata (in <see cref="PluginRunException.Changes"/>).</exception>
    /// <exception cref="PluginRunCanceledException">The option was cancelled after changing metadata.</exception>
    public async Task<IReadOnlyList<MetadataChange>> ExecuteAsync(string pluginName, int optionIndex, IReadOnlyList<Rom>? selectedRoms = null,
        IProgress<double>? progress = null, CancellationToken cancellationToken = default, string? consoleId = null)
    {
        var entry = FindEntry(pluginName)
            ?? throw new InvalidOperationException($"Plugin '{pluginName}' is not loaded.");

        var console = consoleId is null ? null : ConsoleModules.Descriptors.FirstOrDefault(d => d.Id.Equals(consoleId, StringComparison.OrdinalIgnoreCase));
        using var context = CreateContext(entry.Id, entry.Plugin, selectedRoms ?? [], progress, console);
        try
        {
            await entry.Plugin.ExecuteAsync(optionIndex, context, cancellationToken);
        }
        catch (OperationCanceledException ex) when (ex is not IPluginRunChanges && context.Changes.Count > 0)
        {
            _logger.LogInformation("Plugin {Name} was cancelled after changing the metadata of {Count} rom(s)", entry.Id, context.Changes.Count);
            throw new PluginRunCanceledException(entry.Id, context.Changes, ex);
        }
        catch (Exception ex) when (ex is not IPluginRunChanges && ex is not OperationCanceledException && context.Changes.Count > 0)
        {
            _logger.LogWarning("Plugin {Name} failed after changing the metadata of {Count} rom(s): {Message}", entry.Id, context.Changes.Count, ex.Message);
            throw new PluginRunException(entry.Id, context.Changes, ex);
        }
        var changes = context.Changes;
        if (changes.Count > 0)
            _logger.LogInformation("Plugin {Name} changed the metadata of {Count} rom(s)", entry.Id, changes.Count);
        return changes;
    }

    /// <summary>What a failed or cancelled run had changed (<see cref="IPluginRunChanges"/>), or nothing.</summary>
    public static IReadOnlyList<MetadataChange> ChangesOf(Exception? exception) =>
        exception is IPluginRunChanges run ? run.Changes : [];

    /// <summary>Puts back metadata changed by a plugin run, newest first: the stored overrides and the roms in memory.</summary>
    public async Task UndoMetadataAsync(IReadOnlyList<MetadataChange> changes, CancellationToken cancellationToken = default)
    {
        using var scope = _rootServices.CreateScope();
        var store = new MetadataOverrideStore(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        foreach (var change in changes.Reverse())
        {
            await store.RestoreAsync(change.After, change.Before, cancellationToken);
            change.FieldsBefore.Restore(change.Rom);
        }
    }

    /// <summary>Tells plugins with <see cref="ILibraryHooks"/> that files were renamed, moved or deleted.</summary>
    public async Task NotifyFilesChangedAsync(LibraryFilesChanged change)
    {
        if (change.Files.Count == 0) return;
        var entries = change.Console.Length > 0 ? EntriesForConsole(change.Console) : Entries();
        await RunHooksAsync(entries, IsEnabled, nameof(ILibraryHooks.OnFilesChangedAsync), (hooks, context) => hooks.OnFilesChangedAsync(change, context));
    }

    /// <summary>The folder a plugin was loaded from (icons and other files it ships); null when not loaded.</summary>
    public string? PluginDirectory(IPlugin plugin)
    {
        lock (_entries)
            return _entries.FirstOrDefault(e => ReferenceEquals(e.Plugin, plugin))?.DllPath is { } dll ? Path.GetDirectoryName(dll) : null;
    }

    /// <summary>
    /// Tells every loaded <see cref="ILibraryHooks"/> plugin for the console that a scan finished. Plugins run side by
    /// side; one that throws is logged, and one that takes longer than <see cref="HookTimeout"/> is no longer waited
    /// for. Neither stops the others.
    /// </summary>
    /// <param name="isEnabled">Skips plugins the user switched off.</param>
    public Task NotifyScanCompletedAsync(LibraryScanCompleted scan, Func<IPlugin, bool>? isEnabled = null) =>
        RunHooksAsync(EntriesForConsole(scan.Console), isEnabled ?? IsEnabled, nameof(ILibraryHooks.OnScanCompletedAsync),
            (hooks, context) => hooks.OnScanCompletedAsync(scan, context));

    private Task RunHooksAsync(IEnumerable<PluginEntry> entries, Func<IPlugin, bool>? isEnabled, string hook,
        Func<ILibraryHooks, IPluginContext, Task> call) =>
        Task.WhenAll(entries
            .Where(e => e.Plugin is ILibraryHooks && (isEnabled is null || isEnabled(e.Plugin)))
            .Select(e => RunHookAsync(e, hook, call)));

    private async Task RunHookAsync(PluginEntry entry, string hook, Func<ILibraryHooks, IPluginContext, Task> call)
    {
        DefaultPluginContext context;
        try { context = CreateContext(entry.Id, entry.Plugin, []); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Plugin {Name}: cannot prepare {Hook}", entry.Id, hook);
            return;
        }
        // Off the caller's thread: a plugin that blocks synchronously cannot hold up the others.
        var task = Task.Run(() => call((ILibraryHooks)entry.Plugin, context));
        try
        {
            await task.WaitAsync(HookTimeout);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Plugin {Name} did not finish {Hook} within {Seconds} s; no longer waiting for it",
                entry.Id, hook, HookTimeout.TotalSeconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Plugin {Name} failed in {Hook}", entry.Id, hook);
        }
        finally
        {
            // A hook that timed out may still be using its context: release it when the hook really ends.
            _ = task.ContinueWith(t =>
            {
                _ = t.Exception; // observed; logged above when it finished in time
                context.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private DefaultPluginContext CreateContext(string id, IPlugin plugin, IReadOnlyList<Rom> selectedRoms, IProgress<double>? progress = null,
        ConsoleDescriptor? console = null)
    {
        var attr = plugin.GetType().GetCustomAttribute<PluginAttribute>();
        var pluginDataDir = DataDirectory(id);
        return new DefaultPluginContext(
            _rootServices,
            _loggerFactory.CreateLogger(plugin.GetType().FullName ?? id),
            id,
            attr?.Permissions ?? [],
            pluginDataDir,
            Path.Combine(pluginDataDir, "config.json"),
            selectedRoms,
            Host,
            GetSettings(plugin),
            progress,
            console);
    }

    // ── Query helpers ──────────────────────────────────────────────────────

    /// <summary>Returns plugins that apply to a given console name.</summary>
    public IEnumerable<IPlugin> GetPluginsForConsole(string consoleName) => EntriesForConsole(consoleName).Select(e => e.Plugin);

    private List<PluginEntry> EntriesForConsole(string consoleName) =>
        [.. Entries().Where(e => e.Plugin.SupportedConsoles.Count == 0
                              || e.Plugin.SupportedConsoles.Contains(consoleName, StringComparer.OrdinalIgnoreCase))];

    // ── Disposal ───────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        List<PluginEntry> entries;
        lock (_entries)
        {
            entries = [.. _entries];
            _entries.Clear();
        }
        foreach (var entry in entries)
        {
            try { await entry.Plugin.DisposeAsync(); }
            catch { /* best-effort */ }

            if (entry.LoadContext.TryGetTarget(out var ctx) && ctx.IsCollectible)
                ctx.Unload();
        }
    }
}
