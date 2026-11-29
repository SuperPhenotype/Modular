using Avalonia;
using Avalonia.Dialogs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Modular.Core.Backends;
using Modular.Core.Backends.GameBanana;
using Modular.Core.Backends.ModIo;
using Modular.Core.Backends.NexusMods;
using Modular.Core.Collections;
using Modular.Core.Configuration;
using Modular.Core.Database;
using Modular.Core.Metadata;
using Modular.Core.Dependencies;
using Modular.Core.Authentication;
using Modular.Core.Diagnostics;
using Modular.Core.Downloads;
using Modular.Core.GameDetection;
using Modular.Core.Installers;
using Modular.Core.Plugins;
using Modular.Core.Profiles;
using Modular.Core.RateLimiting;
using Modular.Core.Snapshots;
using Modular.Core.Services;
using Modular.Core.Telemetry;
using Modular.Gui.Services;
using Modular.Gui.ViewModels;
using Modular.Switch.Installer;
using Modular.Switch.Scanner;
using Modular.Switch.Totk;

namespace Modular.Gui;

sealed class Program
{
    public static IServiceProvider? Services { get; private set; }

    // Cached instances loaded during async initialization
    private static AppSettings? _settings;
    private static DownloadDatabase? _database;
    private static ModMetadataCache? _metadataCache;
    private static DownloadHistoryService? _downloadHistory;

    private const string MutexName = "Global\\Modular_ModManager_SingleInstance";

    [STAThread]
    public static void Main(string[] args)
    {
        using var mutex = new Mutex(initiallyOwned: false, MutexName);

        if (!mutex.WaitOne(millisecondsTimeout: 0, exitContext: false))
        {
            Console.Error.WriteLine("Modular is already running.");
            return;
        }

        try
        {
            // Run async initialization on a background thread to avoid deadlock issues
            // This ensures async operations complete before any UI context is created
            Task.Run(InitializeServicesAsync).GetAwaiter().GetResult();

            // Build DI container with pre-loaded instances
            Services = ConfigureServices();

            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Fatal error: {ex}");
            throw;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    /// <summary>
    /// Performs async initialization on a background thread before the UI starts.
    /// This avoids deadlock risks from blocking async calls on the UI thread.
    /// </summary>
    private static async Task InitializeServicesAsync()
    {
        // Load configuration
        var configService = new ConfigurationService();
        _settings = await configService.LoadAsync();

        // Load database
        _database = new DownloadDatabase(_settings.DatabasePath);
        await _database.LoadAsync();

        // Load metadata cache
        var cachePath = Path.Combine(
            Path.GetDirectoryName(_settings.DatabasePath) ?? Environment.CurrentDirectory,
            "metadata_cache.json");
        _metadataCache = new ModMetadataCache(cachePath);
        await _metadataCache.LoadAsync();

        // Load download history
        var historyPath = Path.Combine(
            Path.GetDirectoryName(_settings.DatabasePath) ?? Environment.CurrentDirectory,
            "download_history.json");
        _downloadHistory = new DownloadHistoryService(historyPath);
        await _downloadHistory.LoadAsync();
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        // Before Avalonia starts: the X11 backend reads its scale from the environment.
        Gamescope.Initialize();

        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

        // Gamescope is a Wayland compositor that does not host the XDG Desktop Portal,
        // so StorageProvider.OpenFilePickerAsync silently returns nothing under it.
        // UseManagedSystemDialogs switches to Avalonia's in-process file picker which
        // has no DBus or portal dependency.
        if (Gamescope.IsActive)
        {
#pragma warning disable CA1416 // Validate platform compatibility — IsActive is Linux-only
            builder = builder.UseManagedSystemDialogs();
#pragma warning restore CA1416
        }

        return builder;
    }

    private static IServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        // Logging
        services.AddLogging(builder =>
        {
            builder.SetMinimumLevel(LogLevel.Information);
        });

        // Core services - use pre-loaded instances to avoid async-over-sync
        services.AddSingleton<ConfigurationService>();
        services.AddSingleton(_settings!);
        services.AddSingleton(_database!);
        services.AddSingleton(_metadataCache!);
        services.AddSingleton<IRateLimiter, NexusRateLimiter>();

        // Shared resumable downloader (used by backends and the download queue)
        services.AddSingleton(sp =>
            new ResumableDownloader(logger: sp.GetService<ILogger<ResumableDownloader>>()));

        // Backend services
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            var rateLimiter = sp.GetRequiredService<IRateLimiter>();
            var database = sp.GetRequiredService<DownloadDatabase>();
            var metadataCache = sp.GetRequiredService<ModMetadataCache>();
            var logger = sp.GetService<ILogger<NexusModsBackend>>();
            var downloader = sp.GetRequiredService<ResumableDownloader>();
            return new NexusModsBackend(settings, rateLimiter, database, metadataCache, logger, downloader);
        });
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            var logger = sp.GetService<ILogger<GameBananaBackend>>();
            var downloader = sp.GetRequiredService<ResumableDownloader>();
            return new GameBananaBackend(settings, logger, downloader);
        });
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            var logger = sp.GetService<ILogger<ModIoBackend>>();
            var downloader = sp.GetRequiredService<ResumableDownloader>();
            return new ModIoBackend(settings, logger, downloader);
        });
        services.AddSingleton(sp =>
        {
            var registry = new BackendRegistry();
            registry.Register(sp.GetRequiredService<NexusModsBackend>());
            registry.Register(sp.GetRequiredService<GameBananaBackend>());
            registry.Register(sp.GetRequiredService<ModIoBackend>());
            return registry;
        });

        services.AddSingleton<IModCategorySource>(sp => new NexusModCategorySource(
            sp.GetRequiredService<NexusModsBackend>(),
            sp.GetRequiredService<ModMetadataCache>(),
            sp.GetService<ILogger<NexusModCategorySource>>()));

        // Other core services
        services.AddSingleton<IRenameService, RenameService>();
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            var collectionsDir = Path.Combine(
                Path.GetDirectoryName(settings.DatabasePath) ?? Environment.CurrentDirectory,
                "collections");
            return new ModCollectionRepository(collectionsDir);
        });

        // Plugin services
        services.AddSingleton(sp =>
        {
            var logger = sp.GetService<ILogger<PluginLoader>>();
            return new PluginLoader(logger: logger);
        });
        services.AddSingleton(sp =>
        {
            var pluginLoader = sp.GetRequiredService<PluginLoader>();
            var logger = sp.GetService<ILogger<PluginComposer>>();
            return new PluginComposer(pluginLoader, logger);
        });

        // Authentication
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            var logger = sp.GetService<ILogger<NexusSsoClient>>();
            return new NexusSsoClient(settings.NexusApplicationSlug ?? "vortex", logger);
        });
        services.AddSingleton<NexusLogin>();

        // Game detection
        services.AddSingleton<SteamGameScanner>();

        // Installation services
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            var dbPath = Path.Combine(
                Path.GetDirectoryName(settings.DatabasePath) ?? Environment.CurrentDirectory,
                "modular.db");
            var db = new ModularDatabase(dbPath);
            db.InitializeAsync().GetAwaiter().GetResult();
            return db;
        });
        services.AddSingleton(sp =>
        {
            var db = sp.GetRequiredService<ModularDatabase>();
            return new ChangesetManager(db, sp.GetService<ILogger<ChangesetManager>>());
        });
        services.AddSingleton(sp =>
        {
            var db = sp.GetRequiredService<ModularDatabase>();
            var changesetManager = sp.GetRequiredService<ChangesetManager>();
            var logger = sp.GetService<ILogger<SnapshotManager>>();
            // A restore (or profile switch) that needs a released archive downloads it again.
            return new SnapshotManager(db, changesetManager, logger)
            {
                Reacquirer = new Modular.Core.Downloads.ArchiveReacquirer(sp.GetRequiredService<BackendRegistry>())
            };
        });
        services.AddSingleton(sp =>
        {
            var db = sp.GetRequiredService<ModularDatabase>();
            var telemetry = sp.GetService<TelemetryService>();
            var snapshotManager = sp.GetRequiredService<SnapshotManager>();
            var logger = sp.GetService<ILogger<ModInstallationService>>();
            var pluginLoader = sp.GetService<PluginLoader>();

            // Plugin installers and game modules only become install candidates
            // once their plugins are actually loaded.
            pluginLoader?.LoadAllPlugins();

            return new ModInstallationService(
                db, telemetry, snapshotManager, logger, pluginLoader,
                settings: sp.GetRequiredService<AppSettings>(),
                categorySource: sp.GetRequiredService<IModCategorySource>());
        });

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            var installService = sp.GetRequiredService<ModInstallationService>();
            var backends = sp.GetRequiredService<BackendRegistry>();
            var logger = sp.GetService<ILogger<MissingDependencyService>>();
            return new MissingDependencyService(
                backends.GetAll(), installService.ResolveGameAsync, settings.ModsDirectory, logger);
        });

        // Diagnostics
        services.AddSingleton(sp =>
        {
            var pluginLoader = sp.GetRequiredService<PluginLoader>();
            var logger = sp.GetService<ILogger<DiagnosticService>>();
            return new DiagnosticService(pluginLoader, logger);
        });

        // Telemetry
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            var telemetryPath = Path.Combine(
                Path.GetDirectoryName(settings.DatabasePath) ?? Environment.CurrentDirectory,
                "telemetry");
            var logger = sp.GetService<ILogger<TelemetryService>>();
            return new TelemetryService(telemetryPath, logger: logger);
        });

        // Switch services
        services.AddSingleton(sp =>
        {
            var logger = sp.GetService<ILogger<SwitchModScanner>>();
            return new SwitchModScanner(logger);
        });
        services.AddSingleton(sp =>
        {
            var logger = sp.GetService<ILogger<SwitchModInstaller>>();
            return new SwitchModInstaller(logger);
        });
        // Opened on first use: it loads TkSharp's store and embedded game data.
        services.AddSingleton(sp => new Lazy<TotkMergeService>(() => new TotkMergeService(
            sp.GetRequiredService<AppSettings>().SwitchTotk,
            logger: sp.GetService<ILogger<TotkMergeService>>())));

        // GUI services - use pre-loaded instance
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<TrackingCoordinator>();
        services.AddSingleton(_downloadHistory!);
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<AppSettings>();
            var cacheDir = Path.Combine(
                Path.GetDirectoryName(settings.DatabasePath) ?? Environment.CurrentDirectory,
                "thumbnails");
            return new ThumbnailService(cacheDir);
        });

        // ViewModels
        services.AddTransient<MainWindowViewModel>();
        services.AddTransient<ModListViewModel>();
        services.AddTransient<DownloadQueueViewModel>();
        services.AddTransient<SettingsProfilesViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<GameBananaViewModel>();
        services.AddTransient<LibraryViewModel>();
        services.AddTransient<PluginsViewModel>();
        services.AddTransient<GameDetectionViewModel>();
        services.AddTransient<NexusSearchViewModel>();
        services.AddTransient<GameBananaSearchViewModel>();
        services.AddTransient<ModIoViewModel>();
        services.AddTransient<ModIoSearchViewModel>();
        // Sub-ViewModels for combined panels
        services.AddTransient<InstallViewModel>();
        services.AddTransient<InstalledModsViewModel>();
        services.AddTransient<LoadOrderViewModel>();
        services.AddTransient<SwitchInstallViewModel>();
        services.AddTransient<TotkViewModel>();
        services.AddTransient<CollectionViewModel>();
        // Combined wrapper ViewModels
        services.AddTransient<NexusModsViewModel>();
        services.AddTransient<GameBananaPanelViewModel>();
        services.AddTransient<ModIoPanelViewModel>();
        services.AddTransient<BackupsViewModel>();
        services.AddTransient<SnapshotViewModel>();
        services.AddTransient<ModManagerViewModel>();

        return services.BuildServiceProvider();
    }
}
