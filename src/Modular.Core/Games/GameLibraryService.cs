using System.Globalization;
using Microsoft.Extensions.Logging;
using Modular.Core.Database;
using Modular.Core.GameDetection;
using Modular.Core.Modules;
using Modular.Core.Steam;

namespace Modular.Core.Games;

/// <summary>
/// Keeps the game registry current from the stores' own records, for any front end: Steam's
/// <c>appmanifest_*.acf</c> files and <c>shortcuts.vdf</c>, read on <see cref="RefreshAsync"/>
/// and, while <see cref="StartWatching"/> runs, again whenever Steam rewrites one of them.
/// </summary>
/// <remarks>
/// Read-only towards Steam: it never writes Steam's files and never starts or stops Steam. The
/// watch lasts only as long as this object (no daemon, nothing at login): a front end refreshes
/// when it starts, which costs a read of a few small files, and watches while it is open.
/// </remarks>
public sealed class GameLibraryService : IDisposable
{
    private readonly GameRegistry _registry;
    private readonly GameModuleRegistry? _modules;
    private readonly ISteamLocator _locator;
    private readonly ILogger<GameLibraryService>? _logger;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly TimeSpan _debounce;
    private Timer? _pending;

    public GameLibraryService(ModularDatabase database, GameModuleRegistry? modules = null, ISteamLocator? locator = null,
        ILogger<GameLibraryService>? logger = null, TimeSpan? debounce = null)
    {
        _registry = new GameRegistry(database);
        _modules = modules;
        _locator = locator ?? new SteamLocator();
        _logger = logger;
        _debounce = debounce ?? TimeSpan.FromSeconds(1.5);
    }

    public GameRegistry Registry => _registry;

    /// <summary>Raised after a refresh that found changes (on a worker thread).</summary>
    public event EventHandler<IReadOnlyList<GameChange>>? Changed;

    /// <summary>The installations present now, every source.</summary>
    public Task<IReadOnlyList<RegisteredGame>> ListAsync(CancellationToken ct = default) => _registry.ListAsync(presentOnly: true, ct);

    /// <summary>Reads the sources and reconciles the registry with them.</summary>
    public async Task<IReadOnlyList<GameChange>> RefreshAsync(CancellationToken ct = default)
    {
        await _refreshGate.WaitAsync(ct);
        try
        {
            var observed = new List<ObservedGame>();
            var scanned = new HashSet<GameSource>();
            var steamRoot = _locator.FindSteamRoot();
            if (steamRoot is not null)
            {
                observed.AddRange(await ReadSteamGamesAsync(ct));
                scanned.Add(GameSource.Steam);
                if (ReadShortcuts(steamRoot) is { } shortcuts)
                {
                    observed.AddRange(shortcuts);
                    scanned.Add(GameSource.SteamShortcut);
                }
            }
            var changes = await _registry.ApplyAsync(observed, scanned, ct);
            if (changes.Count > 0)
            {
                _logger?.LogInformation("Game registry: {Changes}", string.Join("; ", changes));
                Changed?.Invoke(this, changes);
            }
            return changes;
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// Watches Steam's library manifests, library list and shortcuts while this object lives;
    /// each burst of changes leads to one <see cref="RefreshAsync"/>.
    /// </summary>
    public void StartWatching()
    {
        StopWatching();
        if (_locator.FindSteamRoot() is not { } steamRoot)
            return;

        foreach (var library in new SteamLibraryScanner(_locator).GetLibraryRoots())
            Watch(Path.Combine(library, "steamapps"), "*.acf");
        Watch(Path.Combine(steamRoot, "steamapps"), "libraryfolders.vdf");
        Watch(Path.Combine(steamRoot, "config"), "libraryfolders.vdf");
        if (SteamUserConfig.Find(steamRoot) is { } user)
            Watch(Path.GetDirectoryName(user.ShortcutsPath)!, "shortcuts.vdf");
    }

    public void StopWatching()
    {
        foreach (var watcher in _watchers)
            watcher.Dispose();
        _watchers.Clear();
        _pending?.Dispose();
        _pending = null;
    }

    public void Dispose()
    {
        StopWatching();
        _refreshGate.Dispose();
    }

    private void Watch(string directory, string filter)
    {
        if (!Directory.Exists(directory))
            return;
        try
        {
            var watcher = new FileSystemWatcher(directory, filter)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            watcher.Changed += (_, _) => Schedule();
            watcher.Created += (_, _) => Schedule();
            watcher.Deleted += (_, _) => Schedule();
            watcher.Renamed += (_, _) => Schedule();
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Can't watch {Directory}", directory);
        }
    }

    // Steam rewrites a manifest several times per update; one refresh once it has settled.
    private void Schedule()
    {
        var timer = new Timer(_ => _ = RefreshQuietlyAsync(), null, Timeout.Infinite, Timeout.Infinite);
        Interlocked.Exchange(ref _pending, timer)?.Dispose();
        timer.Change(_debounce, Timeout.InfiniteTimeSpan);
    }

    private async Task RefreshQuietlyAsync()
    {
        try
        {
            await RefreshAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
        {
            _logger?.LogWarning(ex, "Game registry refresh failed");
        }
    }

    private async Task<List<ObservedGame>> ReadSteamGamesAsync(CancellationToken ct)
    {
        var games = new List<ObservedGame>();
        var scanner = new SteamGameScanner(new SteamLibraryScanner(_locator));
        foreach (var g in await scanner.ScanAllAsync(ct))
        {
            if (SteamTools.IsTool(g.AppId, g.DisplayName))
                continue;
            var appId = g.AppId.ToString(CultureInfo.InvariantCulture);
            games.Add(new ObservedGame($"steam:{appId}", GameSource.Steam, appId, g.DisplayName, g.InstallPath, g.LibraryRoot,
                appId, g.SizeOnDisk, g.BuildId, g.IsFullyInstalled, g.ProtonPrefixPath));
        }
        return games;
    }

    /// <summary>Non-Steam games in Steam; null when the shortcuts file can't be read.</summary>
    private List<ObservedGame>? ReadShortcuts(string steamRoot)
    {
        try
        {
            if (SteamShortcutService.ForCurrentUser(steamRoot) is not { } service)
                return null;
            var games = new List<ObservedGame>();
            foreach (var s in service.ListShortcuts().Where(s => s.Exe.Length > 0))
            {
                var exe = SteamShortcut.Unquote(s.Exe);
                var folder = SteamShortcut.Unquote(s.StartDir) is { Length: > 0 } dir ? dir : Path.GetDirectoryName(exe) ?? exe;
                var id = s.AppId.ToString(CultureInfo.InvariantCulture);
                games.Add(new ObservedGame($"shortcut:{id}", GameSource.SteamShortcut, id, s.AppName, folder, null,
                    GameKeyFor(folder), 0, null, true, null));
            }
            return games;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "Can't read Steam shortcuts");
            return null;
        }
    }

    /// <summary>The key a non-Steam game's mods are kept under: the module that claims its folder.</summary>
    private string? GameKeyFor(string folder)
    {
        if (_modules is null || !Directory.Exists(folder))
            return null;
        return _modules.ResolveByPath(folder)?.Module is { } module && module != _modules.Fallback
            ? module.GameIds.FirstOrDefault() ?? module.ModuleId
            : null;
    }
}
