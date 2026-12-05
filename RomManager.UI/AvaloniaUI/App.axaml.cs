using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RomManagerShared;
using RomManagerShared.Base;
using RomManagerShared.Base.Database;
using RomManagerShared.Utils;
using System.Reflection;


namespace AvaloniaUI;

public partial class App : Application
{
    private IHost _host = null!;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // A command or handler that throws is logged and shown instead of closing the app.
        ErrorHandling.Install();

        // Load configuration first
        RomManagerConfiguration.Load("config.json");
        ConsoleModules.Load();

        var builder = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddConsole();
                logging.SetMinimumLevel(LogLevel.Information);
                // Framework chatter (EF Core logs every SQL command at Information) stays out of the log.
                logging.AddFilter("Microsoft", LogLevel.Warning);
                logging.AddFilter("System", LogLevel.Warning);
                // Log file, log panel and parse diagnostics.
                logging.AddProvider(new RomManagerShared.Logging.LogFileProvider());
            })
            .ConfigureServices((hostContext, services) =>
            {
                // config.json as IOptionsMonitor<AppOptions> (reloads with the files)
                services.Configure<AppOptions>(RomManagerConfiguration.Configuration);

                // Register all console-related services
                ConsoleModules.Register(services);

                // EF Core — scoped so each UI action gets its own context
                services.AddDbContext<AppDbContext>(options => { /* configured in OnConfiguring */ },
                    ServiceLifetime.Scoped);

                // Unit of Work is the same scoped DbContext instance
                services.AddScoped<IUnitOfWork>(sp => sp.GetRequiredService<AppDbContext>());

                // Shared utilities
                services.AddScoped<RomHashRepository>();
                services.AddScoped<LibraryScanner>();
                services.AddSingleton<ILibraryRoots, LibraryRoots>();
                services.AddSingleton(_ =>
                {
                    var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("RomManager/1.0");
                    return new ImageCache(Path.Combine(RomManagerConfiguration.GetCachePath(), "Images"), http);
                });

                // Plugin manager — singleton so plugins stay loaded for the app lifetime
                services.AddSingleton<PluginManager>();
            });

        _host = builder.Build();

        var covers = _host.Services.GetRequiredService<ImageCache>();
        covers.AllowDownloads = Settings.Instance.DownloadBoxArt;
        RomViewModel.CoverCache = covers;
        RomManagerShared.Utils.Dat.DiscHashing.UserOverride = Settings.Instance.HashDiscImages;
        if (ConsoleOptionsStore.MigrateLegacy(Settings.Instance) | Settings.Instance.MigrateLibrarySubfolders()) Settings.Instance.Save();
        ConsoleOptionsStore.ApplyAll(_host.Services.GetServices<IConsoleOptions>(), Settings.Instance);

        // Core-library logging (AppLog) goes through the host's providers.
        RomManagerShared.Logging.AppLog.Factory = _host.Services.GetRequiredService<ILoggerFactory>();

        // Create/upgrade the SQLite database before anything queries it; a broken one is moved aside and rebuilt.
        string? brokenDatabase = null;
        string? databaseError = null;
        try
        {
            brokenDatabase = DatabaseStartup.MigrateOrReset(() => new AppDbContext(), AppDbContext.GetDbPath());
        }
        catch (Exception ex)
        {
            databaseError = ex.Message;
            AppLog.Error("The library database cannot be opened", ex);
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Apply persisted theme before the first window opens
            ApplyThemeFromSettings();


            var scope = _host.Services.CreateScope();
            var mainVm = new MainViewModel(scope.ServiceProvider) { Updater = new VelopackUpdater() };
            var s = Settings.Instance;
            desktop.MainWindow = new MainWindow
            {
                DataContext = mainVm,
                Width  = s.WindowWidth  > 0 ? s.WindowWidth  : 1280,
                Height = s.WindowHeight > 0 ? s.WindowHeight : 800,
                Title  = "RomManager",
            };

            RestoreWindowPlacement(desktop.MainWindow, s);

            // Show onboarding wizard on first run (after the main window has rendered)
            desktop.MainWindow.Opened += async (_, _) =>
            {
                try
                {
                    // Plugins load once a window exists: their approval prompts need an owner (without one the
                    // dialog service answers "no" and the plugin would be refused silently).
                    StartPluginLoading();
                    var databaseNotice = brokenDatabase is not null ? string.Format(Strings.App_DatabaseReset, brokenDatabase)
                        : databaseError is not null ? string.Format(Strings.App_DatabaseUnavailable, AppDbContext.GetDbPath(), databaseError)
                        : null;
                    if (databaseNotice is not null)
                        await DialogService.Current.PreviewAsync(Strings.App_DatabaseResetTitle, databaseNotice, [], Strings.Console_Close, showCancel: false);
                    if (OnboardingViewModel.ShouldShow(Settings.Instance, _host.Services.GetRequiredService<ILibraryRoots>()))
                        await DialogService.Current.ShowAsync(new OnboardingViewModel(Settings.Instance));
                    // Cached libraries show immediately; only new/changed files are parsed.
                    await mainVm.RefreshCommand.ExecuteAsync(null);
                    mainVm.ScheduleRescans(Settings.Instance.RescanIntervalHours);
                    if (Settings.Instance.CheckForAppUpdates)
                        await mainVm.CheckForAppUpdateAsync(quiet: true);
                }
                catch (Exception ex) { ErrorHandling.Report(ex, "Startup"); }
            };

            // Running operations, scans or downloads: ask before closing (wait, stop them and quit, quit anyway).
            desktop.MainWindow.Closing += async (sender, e) =>
            {
                var win = (Window)sender!;
                if (!mainVm.CloseConfirmed && mainVm.HasRunningWork)
                {
                    e.Cancel = true;
                    try
                    {
                        if (!await mainVm.ConfirmCloseAsync()) return;
                        mainVm.CloseConfirmed = true;
                        win.Close();
                    }
                    catch (Exception ex) { ErrorHandling.Report(ex, "Close"); }
                    return;
                }
                SaveWindowPlacement(win, s);
            };
            // Plugins and the host get a bounded time to stop; a hung plugin must not keep the process alive.
            desktop.Exit += (_, _) => StopServices(TimeSpan.FromSeconds(5));
        }
        else
        {
            StartPluginLoading();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private bool _pluginsStarted;

    // Loads bundled and user plugins in the background (once).
    private void StartPluginLoading()
    {
        if (_pluginsStarted) return;
        _pluginsStarted = true;
        var pluginManager = _host.Services.GetRequiredService<PluginManager>();
        // Plugins' dialogs; hooks skip plugins switched off in Settings.
        pluginManager.Host = new PluginHost(() => DialogService.Current);
        pluginManager.IsEnabled = p => Settings.Instance.IsPluginEnabled(p.PluginName);
        pluginManager.ApprovalCallback = request => Dispatcher.UIThread.InvokeAsync(() => DialogService.Current.ConfirmAsync(
            Strings.App_AllowPlugin,
            $"{request.Name} {request.Version}" + (request.Author is null ? "" : " " + string.Format(Strings.App_PluginBy, request.Author)) + Environment.NewLine
            + (request.Description is null ? "" : request.Description + Environment.NewLine) + Environment.NewLine
            + string.Format(Strings.Settings_Permissions, request.Permissions.Count == 0 ? Strings.App_None : string.Join(", ", request.Permissions)) + Environment.NewLine
            + string.Format(Strings.App_File, request.DllPath) + Environment.NewLine + Environment.NewLine
            + Strings.App_PluginsRunWithYourUserAccountSAccessOnlyAllowPlu,
            Strings.App_Allow));
        _ = Task.Run(async () =>
        {
            try
            {
                await pluginManager.LoadBundledPluginsAsync(Path.Combine(AppContext.BaseDirectory, "BuiltInPlugins"));
                await pluginManager.LoadPluginsAsync(RomManagerConfiguration.GetPluginsPath());
            }
            catch (Exception ex)
            {
                AppLog.Error("Plugin loading failed", ex);
            }
        });
    }

    private void StopServices(TimeSpan timeout)
    {
        try
        {
            var stopped = Task.Run(async () =>
            {
                if (_host.Services.GetService<PluginManager>() is { } pm) await pm.DisposeAsync();
                await _host.StopAsync();
            }).Wait(timeout);
            if (!stopped) AppLog.Warn($"Plugins or services did not stop within {timeout.TotalSeconds:0} s; exiting anyway");
        }
        catch (Exception ex) { AppLog.Error("Stopping services failed", ex); }
    }

    private static void SaveWindowPlacement(Window win, Settings s)
    {
        try
        {
            s.WindowMaximized = win.WindowState == WindowState.Maximized;
            if (win.WindowState == WindowState.Normal)
            {
                s.WindowWidth  = (int)win.Width;
                s.WindowHeight = (int)win.Height;
                s.WindowX = win.Position.X;
                s.WindowY = win.Position.Y;
            }
            s.Save();
        }
        catch (Exception ex) { AppLog.Warn($"Cannot save the window placement: {ex.Message}"); }
    }

    // Restores the last position only if it is still on a connected screen (monitors change).
    private static void RestoreWindowPlacement(Window win, Settings s)
    {
        if (s.WindowX is { } x && s.WindowY is { } y)
        {
            var topLeft = new PixelPoint(x, y);
            var onScreen = win.Screens.All.Any(sc => sc.WorkingArea.Contains(topLeft + new PixelPoint(40, 20)));
            if (onScreen)
            {
                win.WindowStartupLocation = WindowStartupLocation.Manual;
                win.Position = topLeft;
            }
        }
        if (s.WindowMaximized) win.WindowState = WindowState.Maximized;
    }

    private void ApplyThemeFromSettings()
    {
        var variant = Settings.Instance.Theme switch
        {
            "Dark"  => Avalonia.Styling.ThemeVariant.Dark,
            "Light" => Avalonia.Styling.ThemeVariant.Light,
            _       => Avalonia.Styling.ThemeVariant.Default,
        };
        RequestedThemeVariant = variant;
    }

}
