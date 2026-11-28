using System.ComponentModel;
using Modular.Cli.UI;
using Modular.Core.GameDetection;
using Modular.Core.Modules;
using Spectre.Console.Cli;

namespace Modular.Cli.Commands.GameDetection;

/// <summary>
/// Brings Modular's game registry up to date with the stores' own records (Steam's manifests and
/// shortcuts) and lists every installation it knows, whatever its source.
/// </summary>
public sealed class DetectGamesCommand : AsyncCommand<DetectGamesCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandOption("--engines")]
        [Description("Also detect game engines")]
        public bool DetectEngines { get; init; }

        [CommandOption("--json")]
        [Description("Output as JSON")]
        public bool Json { get; init; }

        [CommandOption("--verbose")]
        [Description("Enable verbose output")]
        public bool Verbose { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        try
        {
            await using var db = await Modular.Cli.Commands.Deployment.DeployCommand.OpenDatabaseAsync();
            var moduleRegistry = new GameModuleRegistry();
            using var library = new Modular.Core.Games.GameLibraryService(db, moduleRegistry);
            var changes = await library.RefreshAsync();
            var games = await library.ListAsync();

            if (settings.Json)
            {
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { changes = changes.Select(c => c.ToString()), games },
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }));
                return 0;
            }

            foreach (var change in changes)
                LiveProgressDisplay.ShowInfo($"Since last time: {change}");
            if (games.Count == 0)
            {
                LiveProgressDisplay.ShowWarning("No games found.");
                return 0;
            }

            var engineDetector = settings.DetectEngines ? new CompositeEngineDetector() : null;
            LiveProgressDisplay.ShowSuccess($"{games.Count} installed game(s):");
            Console.WriteLine();
            foreach (var game in games)
            {
                var sizeStr = game.SizeBytes > 0 ? $" ({game.SizeBytes / (1024.0 * 1024):F0} MB)" : "";
                var status = game.FullyInstalled ? "" : " [INCOMPLETE]";
                var source = game.Source == Modular.Core.Games.GameSource.Steam ? game.SourceId : $"{game.Source}";
                Console.Write($"  [{source}] {game.DisplayName}{sizeStr}{status}");

                // A module is what decides where this game's mods belong, so it is worth showing.
                var module = game.Source == Modular.Core.Games.GameSource.Steam && int.TryParse(game.SourceId, out var appId)
                    ? moduleRegistry.ResolveByAppId(appId)
                    : moduleRegistry.ResolveByPath(game.InstallPath)?.Module is { } m && m != moduleRegistry.Fallback ? m : null;
                if (module != null)
                    Console.Write($" — Module: {module.ModuleId}");

                if (engineDetector != null && Directory.Exists(game.InstallPath) && engineDetector.Detect(game.InstallPath) is { } result)
                    Console.Write($" — Engine: {result.EngineFamily} ({result.Confidence:P0})");
                Console.WriteLine();

                if (settings.Verbose)
                {
                    Console.WriteLine($"    Path: {game.InstallPath}");
                    if (game.LibraryRoot != null)
                        Console.WriteLine($"    Library: {game.LibraryRoot}");
                    if (game.GameKey != null)
                        Console.WriteLine($"    Mods kept under: {game.GameKey}");
                    if (game.ProtonPrefix != null)
                        Console.WriteLine($"    Proton prefix: {game.ProtonPrefix}");
                    if (game.BuildId != null)
                        Console.WriteLine($"    Build id: {game.BuildId}");
                    Console.WriteLine($"    First seen {game.FirstSeen.LocalDateTime:yyyy-MM-dd}, last changed {game.LastChanged.LocalDateTime:yyyy-MM-dd HH:mm}");
                }
            }

            Console.WriteLine();
            LiveProgressDisplay.ShowInfo($"Total: {games.Count} games; {games.Count(g => g.Source == Modular.Core.Games.GameSource.Steam)} from Steam libraries, {games.Count(g => g.Source != Modular.Core.Games.GameSource.Steam)} others");
            return 0;
        }
        catch (Exception ex)
        {
            LiveProgressDisplay.ShowError(ex.Message);
            return 1;
        }
    }
}

/// <summary>
/// Detects the game engine for a specific game path or AppID.
/// </summary>
public sealed class DetectEngineCommand : AsyncCommand<DetectEngineCommand.Settings>
{
    public sealed class Settings : CommandSettings
    {
        [CommandArgument(0, "<path-or-appid>")]
        [Description("Game install path or Steam AppID")]
        public string Target { get; init; } = string.Empty;

        [CommandOption("--all")]
        [Description("Show all detector results, not just the best")]
        public bool All { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        try
        {
            string installPath;

            // Check if target is an AppID
            if (int.TryParse(settings.Target, out var appId))
            {
                var scanner = new SteamGameScanner();
                var games = await scanner.ScanAllAsync();
                var game = games.FirstOrDefault(g => g.AppId == appId);
                if (game == null)
                {
                    LiveProgressDisplay.ShowError($"AppID {appId} not found in Steam libraries.");
                    return 1;
                }
                installPath = game.InstallPath;
                LiveProgressDisplay.ShowInfo($"Game: {game.DisplayName} ({installPath})");
            }
            else
            {
                installPath = settings.Target;
            }

            if (!Directory.Exists(installPath))
            {
                LiveProgressDisplay.ShowError($"Directory not found: {installPath}");
                return 1;
            }

            var detector = new CompositeEngineDetector();

            if (settings.All)
            {
                var results = detector.DetectAll(installPath);
                if (results.Count == 0)
                {
                    LiveProgressDisplay.ShowWarning("No engine detected.");
                    return 0;
                }

                Console.WriteLine("Detection results:");
                foreach (var result in results)
                {
                    Console.WriteLine($"  {result.EngineFamily}: {result.Confidence:P0}");
                    foreach (var evidence in result.Evidence)
                        Console.WriteLine($"    - {evidence}");
                }
            }
            else
            {
                var result = detector.Detect(installPath);
                if (result == null)
                {
                    LiveProgressDisplay.ShowWarning("No engine detected.");
                    return 0;
                }

                LiveProgressDisplay.ShowSuccess($"Engine: {result.EngineFamily} (Confidence: {result.Confidence:P0})");
                Console.WriteLine("Evidence:");
                foreach (var evidence in result.Evidence)
                    Console.WriteLine($"  - {evidence}");

                var resolution = new GameModuleRegistry().ResolveByPath(installPath);
                if (resolution != null)
                {
                    Console.WriteLine(
                        $"Module: {resolution.Module.ModuleId} ({resolution.Match.Confidence:P0})");
                    foreach (var evidence in resolution.Match.Evidence)
                        Console.WriteLine($"  - {evidence}");
                }
            }

            return 0;
        }
        catch (Exception ex)
        {
            LiveProgressDisplay.ShowError(ex.Message);
            return 1;
        }
    }
}
