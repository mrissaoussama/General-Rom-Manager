using System.IO.Compression;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RomManagerShared.Base;
using RomManagerShared.Base.Database;
using RomManagerShared.Base.Library;
using RomManagerShared.Switch;
using RomManagerShared.Utils;

namespace RomManagerTests;

/// <summary>Plugin identity, the services and files plugins get, approvals, imports, hooks and partial runs (roadmap D1–D6).</summary>
[Collection("PluginData")] // PluginManager's static folder overrides
public sealed class PluginSecurityTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("plugin-security").FullName;
    private readonly ServiceProvider _services;

    public PluginSecurityTests()
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={Path.Combine(_dir, "lib.db")}"));
        _services = services.BuildServiceProvider();
        using (var scope = _services.CreateScope())
            scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.Migrate();
        PluginManager.DataRootOverride = Path.Combine(_dir, "data");
        PluginManager.PluginsRootOverride = Path.Combine(_dir, "plugins");
        PluginManager.CoversRootOverride = Path.Combine(_dir, "covers");
    }

    public void Dispose()
    {
        PluginManager.DataRootOverride = null;
        PluginManager.PluginsRootOverride = null;
        PluginManager.CoversRootOverride = null;
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private PluginManager Manager(PluginApprovalStore? store = null) =>
        new(_services, NullLoggerFactory.Instance) { Approvals = store ?? new PluginApprovalStore(Path.Combine(_dir, "approvals.json")) };

    private static string SamplePluginDll()
    {
        var config = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        return Path.Combine(root, "SamplePlugin", "bin", config, "net10.0", "SamplePlugin.dll");
    }

    private string CopySample(string folder)
    {
        Directory.CreateDirectory(folder);
        var dest = Path.Combine(folder, "SamplePlugin.dll");
        File.Copy(SamplePluginDll(), dest, overwrite: true);
        return dest;
    }

    private string SampleZip(string name)
    {
        var zip = Path.Combine(_dir, "zips", name + ".zip");
        Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
        File.Delete(zip);
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        archive.CreateEntryFromFile(SamplePluginDll(), "SamplePlugin.dll");
        archive.CreateEntryFromFile(Path.ChangeExtension(SamplePluginDll(), ".deps.json"), "SamplePlugin.deps.json");
        return zip;
    }

    // ── Test plugins (loaded with PluginManager.AddAsync) ─────────────────

    private abstract class TestPlugin : IPlugin
    {
        public virtual string PluginName => GetType().GetCustomAttributes(typeof(PluginAttribute), false).Cast<PluginAttribute>().Single().Name;
        public string PluginVersion => "1.0.0";
        public string PluginDescription => "";
        public string PluginAuthor => "";
        public IReadOnlyList<string> SupportedConsoles => [];
        public virtual IReadOnlyList<PluginPermission> RequiredPermissions => [];
        public IReadOnlyList<PluginOption> Options => [new PluginOption { Name = "Run" }];
        public bool Disposed { get; private set; }
        public virtual Task InitializeAsync(IPluginContext context) => Task.CompletedTask;
        public virtual Task ExecuteAsync(int optionIndex, IPluginContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    [Plugin("GameMetadataFetcher")] private sealed class ImpostorPlugin : TestPlugin;
    [Plugin("../../Documents")] private sealed class EscapingPlugin : TestPlugin;
    [Plugin("Honest")] private sealed class HonestPlugin : TestPlugin;
    [Plugin("honest")] private sealed class SameNameOtherCasePlugin : TestPlugin;

    [Plugin("Named")]
    private sealed class MismatchedNamePlugin : TestPlugin
    {
        public override string PluginName => "SomethingElse";
    }

    [Plugin("BrokenInit")]
    private sealed class BrokenInitPlugin : TestPlugin
    {
        public override Task InitializeAsync(IPluginContext context) => throw new InvalidOperationException("no");
    }

    [Plugin("Keeper")]
    private sealed class ContextKeeperPlugin : TestPlugin
    {
        public IServiceProvider? Services { get; private set; }
        public override Task InitializeAsync(IPluginContext context)
        {
            Services = context.Services;
            return Task.CompletedTask;
        }
    }

    [Plugin("Writer", Permissions = [PluginPermission.LibraryMetadata])]
    private sealed class WriteThenFailPlugin : TestPlugin
    {
        public bool Cancel { get; set; }
        public override IReadOnlyList<PluginPermission> RequiredPermissions => [PluginPermission.LibraryMetadata];
        public override async Task ExecuteAsync(int optionIndex, IPluginContext context, CancellationToken cancellationToken)
        {
            // Writes in parallel (UpdateMetadataAsync must take that), then fails half-way.
            await Task.WhenAll(context.SelectedRoms.Take(2).Select(rom =>
                context.UpdateMetadataAsync(rom, new RomMetadata { Publisher = "Plugin " + rom.TitleID }, cancellationToken)));
            if (Cancel) throw new OperationCanceledException(cancellationToken);
            throw new HttpRequestException("network gone");
        }
    }

    [Plugin("Secretive")]
    private sealed class SecretPlugin : TestPlugin, IPluginSettings
    {
        public IReadOnlyList<PluginSettingDescriptor> SettingDescriptors =>
            [new("Key", "API key", PluginSettingKind.Secret), new("Name", "Name")];
    }

    private sealed class HookCalls
    {
        public List<string> Calls { get; } = [];
    }

    [Plugin("HookA")]
    private sealed class ThrowingHookPlugin : TestPlugin, ILibraryHooks
    {
        public Task OnScanCompletedAsync(LibraryScanCompleted scan, IPluginContext context) => throw new InvalidOperationException("broken hook");
    }

    [Plugin("HookB")]
    private sealed class SlowHookPlugin : TestPlugin, ILibraryHooks
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task OnScanCompletedAsync(LibraryScanCompleted scan, IPluginContext context) => Release.Task;
    }

    [Plugin("HookC")]
    private sealed class RecordingHookPlugin : TestPlugin, ILibraryHooks
    {
        public int Scans;
        public Task OnScanCompletedAsync(LibraryScanCompleted scan, IPluginContext context)
        {
            Interlocked.Increment(ref Scans);
            return Task.CompletedTask;
        }
    }

    // ── D1: identity ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("IGDB", true)]
    [InlineData("GameTDB", true)]
    [InlineData("My Plugin-1.2_beta", true)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("..", false)]
    [InlineData("../evil", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("C:evil", false)]
    [InlineData(".hidden", false)]
    [InlineData("trailing.", false)]
    [InlineData("a..b", false)]
    [InlineData("CON", false)]
    [InlineData("nul.txt", false)]
    [InlineData("Ünïcödé", false)]
    public void PluginIds_AreSafeFolderNames(string id, bool valid) => PluginIds.IsValid(id).Should().Be(valid);

    [Fact]
    public void PluginIds_HaveAMaximumLength()
    {
        PluginIds.IsValid(new string('a', PluginIds.MaxLength)).Should().BeTrue();
        PluginIds.IsValid(new string('a', PluginIds.MaxLength + 1)).Should().BeFalse();
    }

    [Fact]
    public void DataDirectory_StaysInsideTheDataFolder()
    {
        PluginManager.DataDirectory("IGDB").Should().Be(Path.Combine(_dir, "data", "IGDB"));
        FluentActions.Invoking(() => PluginManager.DataDirectory("../../Documents")).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => PluginManager.DataDirectory(Path.Combine(_dir, "elsewhere"))).Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task InvalidAndMismatchedNames_AreRefused()
    {
        await using var manager = Manager();
        var escaping = new EscapingPlugin();
        var mismatched = new MismatchedNamePlugin();

        (await manager.AddAsync(escaping)).Should().BeFalse();
        (await manager.AddAsync(mismatched)).Should().BeFalse();

        manager.Plugins.Should().BeEmpty();
        escaping.Disposed.Should().BeTrue();
        mismatched.Disposed.Should().BeTrue();
        manager.Failures.Select(f => f.Reason).Should().Contain(r => r.StartsWith("has an invalid name", StringComparison.Ordinal))
            .And.Contain(r => r.Contains("differs from its [Plugin] name", StringComparison.Ordinal));
        Directory.Exists(Path.Combine(_dir, "Documents")).Should().BeFalse();
    }

    [Fact]
    public async Task ASecondPluginWithTheSameName_IsRefused()
    {
        await using var manager = Manager();
        (await manager.AddAsync(new HonestPlugin())).Should().BeTrue();

        (await manager.AddAsync(new SameNameOtherCasePlugin())).Should().BeFalse();

        manager.Plugins.Should().ContainSingle().Which.Should().BeOfType<HonestPlugin>();
        manager.Failures.Should().ContainSingle().Which.Reason.Should().Contain("already loaded");
    }

    [Fact]
    public async Task AUserPlugin_CannotTakeABundledPluginsName()
    {
        await using var manager = Manager();
        CopySample(Path.Combine(_dir, "bundled", "Sample"));
        await manager.LoadBundledPluginsAsync(Path.Combine(_dir, "bundled"));
        var bundled = manager.Plugins.Should().ContainSingle().Subject;
        PluginManager.SaveSettings(bundled, new Dictionary<string, string> { ["ApiKey"] = "bundled-secret" });

        // The same plugin dropped into the user folder: refused before anyone is asked to approve it.
        var asked = false;
        manager.ApprovalCallback = _ => { asked = true; return Task.FromResult(true); };
        CopySample(Path.Combine(_dir, "plugins", "Copy"));
        await manager.LoadPluginsAsync(Path.Combine(_dir, "plugins"), askForApproval: true);
        // And an in-process impostor with the bundled name.
        (await manager.AddAsync(new ImpostorPlugin(), bundled: false)).Should().BeFalse();

        asked.Should().BeFalse();
        manager.Plugins.Should().ContainSingle().Which.Should().BeSameAs(bundled);
        manager.Failures.Should().HaveCount(2).And.OnlyContain(f => f.Reason.Contains("already loaded", StringComparison.Ordinal));
        (await manager.ExecuteAsync("GameMetadataFetcher", 1, [], cancellationToken: TestContext.Current.CancellationToken)).Should().BeEmpty(); // runs the bundled one
    }

    [Fact]
    public async Task EveryBundledPlugin_LoadsFromItsBuildOutput()
    {
        // Built with EnableDynamicLoading (deps.json next to each DLL, no copy of the contract).
        var config = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var bundled = Path.Combine(_dir, "bundled");
        foreach (var project in Directory.EnumerateDirectories(Path.Combine(repo, "Plugins")).Append(Path.Combine(repo, "SamplePlugin")))
        {
            var output = Path.Combine(project, "bin", config, "net10.0");
            var dest = Directory.CreateDirectory(Path.Combine(bundled, Path.GetFileName(project))).FullName;
            foreach (var file in Directory.EnumerateFiles(output))
                File.Copy(file, Path.Combine(dest, Path.GetFileName(file)));
            Directory.EnumerateFiles(dest, "RomManager.Abstractions.dll").Should().BeEmpty();
            Directory.EnumerateFiles(dest, "*.deps.json").Should().ContainSingle();
        }
        await using var manager = Manager();

        await manager.LoadBundledPluginsAsync(bundled);

        manager.Failures.Should().BeEmpty();
        manager.Plugins.Select(p => p.PluginName).Should().BeEquivalentTo("GameTDB", "IGDB", "Playlists", "WebSearch", "GameMetadataFetcher");
    }

    // ── D2: services ──────────────────────────────────────────────────────

    [Fact]
    public void Services_AreAnAllowList()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_ => new PluginManager(new ServiceCollection().BuildServiceProvider(), NullLoggerFactory.Instance));
        services.AddSingleton(_ => (RomHashRepository)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RomHashRepository)));
        services.AddSingleton(new HookCalls());
        using var root = services.BuildServiceProvider();
        var all = Enum.GetValues<PluginPermission>();
        using var ctx = new DefaultPluginContext(root, NullLogger.Instance, "Test", all, _dir, Path.Combine(_dir, "config.json"), [], null);

        // These resolve everything else: never handed out, whatever was approved.
        ctx.Services.GetService<IServiceProvider>().Should().BeNull();
        ctx.Services.GetService<IServiceScopeFactory>().Should().BeNull();
        ctx.Services.GetService<PluginManager>().Should().BeNull();
        ctx.Services.GetServices<PluginManager>().Should().BeEmpty();
        // Anything not on the list (here a test type) is hidden too.
        ctx.Services.GetService<HookCalls>().Should().BeNull();
        // Allowed: logging always, database services with Database.
        ctx.Services.GetService<ILoggerFactory>().Should().NotBeNull();
        ctx.Services.GetService<ILogger<PluginSecurityTests>>().Should().NotBeNull();
        ctx.Services.GetService<RomHashRepository>().Should().NotBeNull();

        using var noDatabase = new DefaultPluginContext(root, NullLogger.Instance, "Test", [], _dir, Path.Combine(_dir, "config.json"), [], null);
        noDatabase.Services.GetService<RomHashRepository>().Should().BeNull();
        noDatabase.Services.GetService<ILoggerFactory>().Should().NotBeNull();
    }

    [Fact]
    public async Task TheInitContext_IsDisposedAfterInitialize()
    {
        await using var manager = Manager();
        var plugin = new ContextKeeperPlugin();
        (await manager.AddAsync(plugin)).Should().BeTrue();

        // The scope behind it is gone: a plugin cannot keep using it after InitializeAsync.
        plugin.Services!.Invoking(s => s.GetService<ILoggerFactory>()).Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task AFailedInitialize_DisposesThePlugin()
    {
        await using var manager = Manager();
        var plugin = new BrokenInitPlugin();

        (await manager.AddAsync(plugin)).Should().BeFalse();

        plugin.Disposed.Should().BeTrue();
        manager.Failures.Should().ContainSingle().Which.Reason.Should().StartWith("failed to start");
    }

    // ── API version ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(PluginApi.Version, 0, true)]
    [InlineData(PluginApi.Version, PluginApi.Minor, true)]
    [InlineData(PluginApi.Version, PluginApi.Minor + 1, false)]
    [InlineData(PluginApi.Version + 1, 0, false)]
    [InlineData(PluginApi.Version - 1, 0, false)]
    public void ApiVersions_SameMajor_MinorNoNewerThanTheApp(int major, int minor, bool loads) =>
        PluginManager.IsApiCompatible(major, minor).Should().Be(loads);

    [Fact]
    public void OneArgumentApiVersion_MeansMinorZero()
    {
        var old = new PluginApiVersionAttribute(1);
        (old.Version, old.Minor).Should().Be((1, 0));
        PluginManager.IsApiCompatible(old.Version, old.Minor).Should().BeTrue();
    }

    // ── D3: import and data ───────────────────────────────────────────────

    [Fact]
    public async Task Import_Fresh_ThenReimportWhileLoaded_KeepsDataAndWaitsForRestart()
    {
        var store = new PluginApprovalStore(Path.Combine(_dir, "approvals.json"));
        var plugins = Path.Combine(_dir, "plugins");
        await using (var manager = Manager(store))
        {
            manager.ApprovalCallback = _ => Task.FromResult(true);

            var first = await manager.ImportPluginAsync(SampleZip("Sample"));

            first.Should().Be(new PluginImportResult("Sample", Path.Combine(plugins, "Sample"), RestartRequired: false));
            var plugin = manager.Plugins.Should().ContainSingle().Subject;
            PluginManager.SaveSettings(plugin, new Dictionary<string, string> { ["ApiKey"] = "keep-me", ["Covers"] = "false" });

            var again = await manager.ImportPluginAsync(SampleZip("Sample"));

            again.RestartRequired.Should().BeTrue();
            Directory.Exists(Path.Combine(plugins, ".pending", "Sample")).Should().BeTrue();
            manager.Plugins.Should().ContainSingle();
            PluginManager.GetSettings(plugin)["ApiKey"].Should().Be("keep-me");
        }

        // Next start: the pending version replaces the old folder before plugins load, and the data is still there.
        await using var restarted = Manager(new PluginApprovalStore(store.Path));
        await restarted.LoadPluginsAsync(plugins);

        Directory.Exists(Path.Combine(plugins, ".pending", "Sample")).Should().BeFalse();
        var reloaded = restarted.Plugins.Should().ContainSingle().Subject;
        PluginManager.GetSettings(reloaded)["ApiKey"].Should().Be("keep-me");
        PluginManager.GetSettings(reloaded)["Covers"].Should().Be("false");
    }

    [Fact]
    public async Task Import_OfAPluginThatIsNotLoaded_ReplacesItAtOnce()
    {
        await using var manager = Manager();
        var dest = Path.Combine(_dir, "plugins", "Sample");
        Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "old.txt"), "old version");
        manager.ApprovalCallback = _ => Task.FromResult(true);

        var result = await manager.ImportPluginAsync(SampleZip("Sample"));

        result.RestartRequired.Should().BeFalse();
        File.Exists(Path.Combine(dest, "old.txt")).Should().BeFalse();
        File.Exists(Path.Combine(dest, "SamplePlugin.dll")).Should().BeTrue();
        manager.Plugins.Should().ContainSingle();
        Directory.EnumerateDirectories(Path.Combine(_dir, "plugins", ".staging")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("../evil.dll")]
    [InlineData("sub/../../evil.dll")]
    public async Task Import_RefusesPathsLeavingTheFolder(string entryName)
    {
        var zip = Path.Combine(_dir, "Evil.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry(entryName).Open()))
            writer.Write("x");
        await using var manager = Manager();

        await manager.Awaiting(m => m.ImportPluginAsync(zip)).Should().ThrowAsync<InvalidDataException>();

        File.Exists(Path.Combine(_dir, "plugins", "evil.dll")).Should().BeFalse();
        File.Exists(Path.Combine(_dir, "evil.dll")).Should().BeFalse();
        Directory.Exists(Path.Combine(_dir, "plugins", "Evil")).Should().BeFalse();
    }

    [Fact]
    public async Task Import_RefusesZipsThatExpandTooMuch()
    {
        var zip = Path.Combine(_dir, "Big.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        using (var stream = archive.CreateEntry("Big.dll").Open())
            stream.Write(new byte[64 * 1024]);
        var limit = PluginManager.MaxImportBytes;
        PluginManager.MaxImportBytes = 16 * 1024;
        try
        {
            await using var manager = Manager();
            await manager.Awaiting(m => m.ImportPluginAsync(zip)).Should().ThrowAsync<InvalidDataException>();
            Directory.Exists(Path.Combine(_dir, "plugins", "Big")).Should().BeFalse();
        }
        finally { PluginManager.MaxImportBytes = limit; }
    }

    [Fact]
    public async Task OldDataFolders_InThePluginsFolder_AreMovedOnce()
    {
        var legacy = Path.Combine(_dir, "plugins", "Honest");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "settings.json"), "{}");
        await using var manager = Manager();

        (await manager.AddAsync(new HonestPlugin())).Should().BeTrue();

        File.Exists(Path.Combine(_dir, "data", "Honest", "settings.json")).Should().BeTrue();
        Directory.Exists(legacy).Should().BeFalse();
    }

    // ── D4: partial runs ──────────────────────────────────────────────────

    private static SwitchGame Game(string id) => new() { TitleID = id, Titles = [new RomTitle(id)], Path = $"/roms/{id}.nsp", Publisher = "Original" };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangesBeforeAFailureOrCancel_CanBeUndone(bool cancel)
    {
        await using var manager = Manager();
        (await manager.AddAsync(new WriteThenFailPlugin { Cancel = cancel })).Should().BeTrue();
        var roms = new[] { Game("0100A"), Game("0100B") };

        var thrown = await manager.Awaiting(m => m.ExecuteAsync("Writer", 0, roms, cancellationToken: TestContext.Current.CancellationToken)).Should().ThrowAsync<Exception>();

        var run = thrown.Which.Should().BeAssignableTo<IPluginRunChanges>().Subject;
        if (cancel) thrown.Which.Should().BeOfType<PluginRunCanceledException>().And.BeAssignableTo<OperationCanceledException>();
        else thrown.Which.Should().BeOfType<PluginRunException>().Which.InnerException.Should().BeOfType<HttpRequestException>();
        run.Changes.Should().HaveCount(2);
        PluginManager.ChangesOf(thrown.Which).Should().BeSameAs(run.Changes);
        roms.Select(r => r.Publisher).Should().OnlyContain(p => p!.StartsWith("Plugin ", StringComparison.Ordinal));

        await manager.UndoMetadataAsync(run.Changes, TestContext.Current.CancellationToken);

        roms.Select(r => r.Publisher).Should().OnlyContain(p => p == "Original");
        using var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().RomMetadataOverrides.Should().BeEmpty();
    }

    // ── D5: approvals pin every DLL ───────────────────────────────────────

    [Fact]
    public void FolderHash_ChangesWithAnyDll_AndChecksLoadedBytes()
    {
        var folder = Path.Combine(_dir, "hash");
        var main = CopySample(folder);
        var dep = Path.Combine(folder, "Dependency.dll");
        File.WriteAllBytes(dep, [1, 2, 3]);
        var bytes = File.ReadAllBytes(main);

        var before = PluginFolderHash.Compute(folder, recursive: true, main, bytes);
        File.WriteAllBytes(dep, [1, 2, 4]);
        var after = PluginFolderHash.Compute(folder, recursive: true, main, bytes);

        after.Combined.Should().NotBe(before.Combined);
        before.Matches(dep, [1, 2, 3]).Should().BeTrue();
        before.Matches(dep, [1, 2, 4]).Should().BeFalse();
        before.Matches(Path.Combine(folder, "Planted.dll"), [9]).Should().BeFalse(); // not there when hashed
    }

    [Fact]
    public async Task ApprovalIsAskedAgain_WhenADependencyChanges()
    {
        var folder = Path.Combine(_dir, "plugins", "Sample");
        CopySample(folder);
        File.Copy(Path.ChangeExtension(SamplePluginDll(), ".deps.json"), Path.Combine(folder, "SamplePlugin.deps.json"));
        File.WriteAllBytes(Path.Combine(folder, "Dependency.dll"), [1, 2, 3]);
        var store = new PluginApprovalStore(Path.Combine(_dir, "approvals.json"));
        await using (var first = Manager(store))
        {
            first.ApprovalCallback = _ => Task.FromResult(true);
            await first.LoadPluginsAsync(Path.Combine(_dir, "plugins"), askForApproval: true);
            first.Plugins.Should().ContainSingle();
            // With a deps.json only the plugin's own DLL is probed: no failure for the dependency.
            first.Failures.Should().BeEmpty();
        }

        File.WriteAllBytes(Path.Combine(folder, "Dependency.dll"), [1, 2, 4]);
        await using var second = Manager(new PluginApprovalStore(store.Path));
        await second.LoadPluginsAsync(Path.Combine(_dir, "plugins"));

        second.Plugins.Should().BeEmpty();
        second.Failures.Should().ContainSingle().Which.Reason.Should().StartWith("not approved");
    }

    [Fact]
    public void Approvals_AreWrittenAtomically_AndMovedFromThePluginsFolder()
    {
        var legacy = Path.Combine(_dir, "plugins", "approvals.json");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        var old = new PluginApprovalStore(legacy);
        var request = new PluginApprovalRequest("P", "1.0", null, null, [PluginPermission.Network], "p.dll", "AA");
        old.Approve(request);
        File.Exists(legacy + ".tmp").Should().BeFalse();

        var store = new PluginApprovalStore(Path.Combine(_dir, "base", "plugin-approvals.json"));
        store.MigrateFrom(legacy);

        store.IsApproved(request).Should().BeTrue();
        File.Exists(legacy).Should().BeFalse();
    }

    // ── D6: hooks, secrets ────────────────────────────────────────────────

    [Fact]
    public async Task Hooks_RunIndependently_AndSlowOnesTimeOut()
    {
        await using var manager = Manager();
        manager.HookTimeout = TimeSpan.FromMilliseconds(300);
        var slow = new SlowHookPlugin();
        var recording = new RecordingHookPlugin();
        foreach (var plugin in new TestPlugin[] { new ThrowingHookPlugin(), slow, recording })
            (await manager.AddAsync(plugin)).Should().BeTrue();

        await TestWait.For(manager.NotifyScanCompletedAsync(new LibraryScanCompleted("Switch", [], [], [])), TimeSpan.FromSeconds(20), "the hooks");

        recording.Scans.Should().Be(1);
        slow.Release.TrySetResult();
    }

    [Fact]
    public void Secrets_RoundTrip_AndAnUnreadableOneIsNotOverwritten()
    {
        SecretProtector.TryUnprotect(SecretProtector.Protect("k-123"), out var plain).Should().BeTrue();
        plain.Should().Be("k-123");
        if (OperatingSystem.IsWindows()) SecretProtector.Protect("k-123").Should().StartWith("dpapi:");
        SecretProtector.TryUnprotect("dpapi:not-base64!", out var unreadable).Should().BeFalse();
        unreadable.Should().BeEmpty();

        // A secret saved by another user or machine reads as empty; saving the form must not wipe it.
        var plugin = new SecretPlugin();
        var file = Path.Combine(PluginManager.DataDirectory("Secretive"), "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{ "Key": "dpapi:AAAA", "Name": "x" }""");
        PluginManager.GetSettings(plugin)["Key"].Should().BeEmpty();

        PluginManager.SaveSettings(plugin, new Dictionary<string, string> { ["Key"] = "", ["Name"] = "y" });

        File.ReadAllText(file).Should().Contain("dpapi:AAAA");
        PluginManager.GetSettings(plugin)["Name"].Should().Be("y");
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(file).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);

        // A new value replaces it.
        PluginManager.SaveSettings(plugin, new Dictionary<string, string> { ["Key"] = "new", ["Name"] = "y" });
        PluginManager.GetSettings(plugin)["Key"].Should().Be("new");
    }
}
