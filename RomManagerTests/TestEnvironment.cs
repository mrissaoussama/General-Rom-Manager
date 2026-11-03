using System.Runtime.CompilerServices;
using AvaloniaUI.Utils;
using RomManagerShared.Configuration;

namespace RomManagerTests;

/// <summary>
/// Runs before any test: settings.json and the base folder (database, logs, plugin data, approvals) go to a temp
/// folder, so tests never read or write the developer's own settings and library. The folder is deleted at exit.
/// </summary>
internal static class TestEnvironment
{
    public static string Root { get; } = Directory.CreateTempSubdirectory("rm-tests-").FullName;

    /// <summary>The base folder tests see (instead of config.local.json's or %AppData%/GeneralRomManager).</summary>
    public static string BaseFolder => Path.Combine(Root, "base");

    [ModuleInitializer]
    internal static void Initialize()
    {
        RomManagerConfiguration.BaseFolderOverride = BaseFolder;
        Settings.Store = new JsonSettingsStore(Path.Combine(Root, "settings.json"));
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a file may still be open */ }
        };
    }
}

/// <summary>Tests that swap process-wide state (DialogService.Current, Settings.Store) run alone.</summary>
[CollectionDefinition(nameof(DialogServiceTests), DisableParallelization = true)]
public sealed class DialogServiceCollection;
