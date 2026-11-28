using Microsoft.Extensions.DependencyInjection;
using Modular.Cli.Commands;
using Modular.Cli.Commands.Deployment;
using Modular.Cli.Commands.Diagnostics;
using Modular.Cli.Commands.GameDetection;
using Modular.Cli.Commands.Modules;
using Modular.Cli.Commands.Plugins;
using Modular.Cli.Commands.Profile;
using Modular.Cli.Commands.Steam;
using Modular.Cli.Commands.Switch;
using Modular.Cli.Commands.Switch.Totk;
using Modular.Cli.Commands.Telemetry;
using Modular.Cli.Infrastructure;
using Spectre.Console.Cli;

namespace Modular.Cli;

class Program
{
    static int Main(string[] args)
    {
        var services = new ServiceCollection();
        services.ConfigureServices();

        var registrar = new TypeRegistrar(services);
        var app = new CommandApp(registrar);

        app.Configure(config =>
        {
            config.SetApplicationName("modular");
            config.SetApplicationVersion("1.0.0");

            // Default command when no arguments provided runs interactive mode
            config.AddCommand<InteractiveCommand>("")
                .IsHidden();

            // Download command
            config.AddCommand<DownloadCommand>("download")
                .WithDescription("Download mods from a backend")
                .WithExample("download", "stardewvalley")
                .WithExample("download", "--backend", "nexusmods", "skyrimspecialedition")
                .WithExample("download", "--all");

            // Rename command
            config.AddCommand<RenameCommand>("rename")
                .WithDescription("Rename mod folders to human-readable names")
                .WithExample("rename", "stardewvalley")
                .WithExample("rename", "--organize-by-category");

            // Fetch command
            config.AddCommand<FetchCommand>("fetch")
                .WithDescription("Fetch and cache mod metadata without renaming")
                .WithExample("fetch", "stardewvalley");

            // Login command
            config.AddCommand<LoginCommand>("login")
                .WithDescription("Authenticate with NexusMods via browser SSO");

            // nxm:// links from "Mod Manager Download" buttons
            config.AddCommand<NxmCommand>("nxm")
                .WithDescription("Download a NexusMods nxm:// link, or register Modular as the nxm handler")
                .WithExample("nxm", "nxm://cyberpunk2077/mods/107/files/12345?key=abc&expires=1700000000")
                .WithExample("nxm", "--register");

            // Diagnostics command group
            config.AddBranch("diagnostics", diagnostics =>
            {
                diagnostics.SetDescription("Run system diagnostics");

                diagnostics.AddCommand<DiagnosticsCommand>("run")
                    .WithDescription("Run system diagnostics")
                    .WithExample("diagnostics", "run")
                    .WithExample("diagnostics", "run", "--json");

                diagnostics.AddCommand<ValidatePluginCommand>("validate")
                    .WithDescription("Validate a plugin manifest")
                    .WithExample("diagnostics", "validate", "./my-plugin");
            });

            // Profile command group
            config.AddBranch("profile", profile =>
            {
                profile.SetDescription("Profiles: named loadouts of a game's mods to switch between");

                profile.AddCommand<ProfileListCommand>("list")
                    .WithDescription("A game's profiles, and which one it's on")
                    .WithExample("profile", "list", "--game", "1086940");

                profile.AddCommand<ProfileCreateCommand>("create")
                    .WithDescription("Save the current mods as a profile and put the game on it (or start one from a snapshot)")
                    .WithExample("profile", "create", "Solo", "--game", "1086940")
                    .WithExample("profile", "create", "Family", "--game", "1086940", "--from-snapshot", "a1b2c3d4e5f6");

                profile.AddCommand<ProfileSwitchCommand>("switch")
                    .WithDescription("Save the profile you're on and put another one's mods in place")
                    .WithExample("profile", "switch", "Family", "--game", "1086940")
                    .WithExample("profile", "switch", "Solo", "--game", "1086940", "--with-version");

                profile.AddCommand<ProfileSaveCommand>("save")
                    .WithDescription("Save the current mods into the active profile now");

                profile.AddCommand<ProfileAttachCommand>("attach")
                    .WithDescription("Make a snapshot a profile's state")
                    .WithExample("profile", "attach", "Solo", "--game", "1086940", "--snapshot", "a1b2c3d4e5f6");

                profile.AddCommand<ProfileRenameCommand>("rename")
                    .WithDescription("Rename a profile");

                profile.AddCommand<ProfileDeleteCommand>("delete")
                    .WithDescription("Delete a profile (its snapshots stay; the game's mods aren't touched)");

                profile.AddCommand<ProfileExportCommand>("export")
                    .WithDescription("Export a mod pack file")
                    .WithExample("profile", "export", "my-profile")
                    .WithExample("profile", "export", "my-profile", "--format", "archive");

                profile.AddCommand<ProfileImportCommand>("import")
                    .WithDescription("Import a mod pack file")
                    .WithExample("profile", "import", "./my-profile.json");

            });

            // Plugins command group
            config.AddBranch("plugins", plugins =>
            {
                plugins.SetDescription("Manage plugins");

                plugins.AddCommand<PluginsListCommand>("list")
                    .WithDescription("List installed and available plugins")
                    .WithExample("plugins", "list")
                    .WithExample("plugins", "list", "--marketplace");

                plugins.AddCommand<PluginsInstallCommand>("install")
                    .WithDescription("Install a plugin from marketplace")
                    .WithExample("plugins", "install", "my-plugin");

                plugins.AddCommand<PluginsUpdateCommand>("update")
                    .WithDescription("Check for and apply plugin updates");

                plugins.AddCommand<PluginsRemoveCommand>("remove")
                    .WithDescription("Remove an installed plugin")
                    .WithExample("plugins", "remove", "my-plugin");
            });

            // Search command
            config.AddCommand<SearchCommand>("search")
                .WithDescription("Search for mods on a backend")
                .WithExample("search", "SKSE64", "--game", "skyrimspecialedition")
                .WithExample("search", "armor retexture", "--sort", "downloads", "--limit", "10");

            // Info command
            config.AddCommand<InfoCommand>("info")
                .WithDescription("Show one mod's details, listed requirements and files, without downloading it")
                .WithExample("info", "https://www.nexusmods.com/baldursgate3/mods/23675")
                .WithExample("info", "23671", "--game", "baldursgate3", "--description")
                .WithExample("info", "--backend", "modio", "4345659", "--all-files");

            // Browse command
            config.AddCommand<BrowseCommand>("browse")
                .WithDescription("Browse trending, latest, or recently updated mods")
                .WithExample("browse", "trending", "--game", "skyrimspecialedition")
                .WithExample("browse", "latest", "--game", "stardewvalley")
                .WithExample("browse", "updated", "--game", "skyrimspecialedition", "--period", "1w");

            // Collection command group
            config.AddBranch("collection", collection =>
            {
                collection.SetDescription("Manage mod collections");

                collection.AddCommand<CollectionCreateCommand>("create")
                    .WithDescription("Create a new collection")
                    .WithExample("collection", "create", "My Skyrim Build", "--game", "skyrimspecialedition");

                collection.AddCommand<CollectionListCommand>("list")
                    .WithDescription("List all collections");

                collection.AddCommand<CollectionShowCommand>("show")
                    .WithDescription("Show collection details")
                    .WithExample("collection", "show", "My Skyrim Build");

                collection.AddCommand<CollectionAddCommand>("add")
                    .WithDescription("Add a mod to a collection")
                    .WithExample("collection", "add", "My Skyrim Build", "1234", "--file-id", "5678");

                collection.AddCommand<CollectionRemoveCommand>("remove")
                    .WithDescription("Remove a mod from a collection")
                    .WithExample("collection", "remove", "My Skyrim Build", "1234");

                collection.AddCommand<CollectionDownloadCommand>("download")
                    .WithDescription("Download all mods in a collection")
                    .WithExample("collection", "download", "My Skyrim Build", "--verify");

                collection.AddCommand<CollectionVerifyCommand>("verify")
                    .WithDescription("Verify downloaded collection files")
                    .WithExample("collection", "verify", "My Skyrim Build");

                collection.AddCommand<CollectionExportCommand>("export")
                    .WithDescription("Export a collection to a JSON file")
                    .WithExample("collection", "export", "My Skyrim Build", "--output", "./export.json");

                collection.AddCommand<CollectionImportCommand>("import")
                    .WithDescription("Import a collection from a JSON file")
                    .WithExample("collection", "import", "./export.json");

                collection.AddCommand<CollectionCheckUpdatesCommand>("check-updates")
                    .WithDescription("Check for updates to mods in a collection")
                    .WithExample("collection", "check-updates", "My Skyrim Build");
            });

            // Mod installation commands
            config.AddCommand<TrackCommand>("track")
                .WithDescription("Track mods on NexusMods, or subscribe on mod.io (Baldur's Gate 3 subscriptions are handed to the game's own mod manager)")
                .WithExample("track", "1933", "--game", "baldursgate3")
                .WithExample("track", "https://www.nexusmods.com/baldursgate3/mods/1933")
                .WithExample("track", "--backend", "modio", "4345659")
                .WithExample("track", "https://mod.io/g/baldursgate3/m/alfira-joins-the-party", "--prefer", "modio");

            config.AddCommand<UntrackCommand>("untrack")
                .WithDescription("Untrack mods on NexusMods, or unsubscribe on mod.io (removing the game's copy for Baldur's Gate 3)")
                .WithExample("untrack", "1933", "--game", "baldursgate3")
                .WithExample("untrack", "--backend", "modio", "4345659");

            config.AddCommand<TrackedCommand>("tracked")
                .WithDescription("List your NexusMods tracked mods or mod.io subscriptions")
                .WithExample("tracked", "--game", "baldursgate3")
                .WithExample("tracked", "--backend", "modio");

            config.AddCommand<SyncCommand>("sync")
                .WithDescription("Record what Baldur's Gate 3's own mod manager has downloaded, and report updates, leftovers and duplicates")
                .WithExample("sync")
                .WithExample("sync", "--game", "1086940");

            config.AddCommand<InstallCommand>("install")
                .WithDescription("Install a mod archive to a game directory")
                .WithExample("install", "mod.zip", "--game", "730")
                .WithExample("install", "mod.zip", "--game", "Counter-Strike")
                .WithExample("install", "mod.zip", "--game", "/path/to/game", "--dry-run")
                .WithExample("install", "mod.zip", "--game", "730", "--force");

            config.AddCommand<UninstallCommand>("uninstall")
                .WithDescription("Uninstall a mod by changeset ID, or by game and mod id")
                .WithExample("uninstall", "a1b2c3d4e5f6")
                .WithExample("uninstall", "--game", "1091500", "--mod", "my-mod");

            config.AddBranch("modlist", modlist =>
            {
                modlist.SetDescription("Share a game's installed mods as a list another Modular can install");
                modlist.AddCommand<ModListExportCommand>("export")
                    .WithDescription("Write a game's installed mods to a .modular-modlist.json file")
                    .WithExample("modlist", "export", "--game", "1091500");
                modlist.AddCommand<ModListImportCommand>("import")
                    .WithDescription("Show (or with --apply, install) the mods of a list")
                    .WithExample("modlist", "import", "Cyberpunk-2077.modular-modlist.json");
            });

            config.AddBranch("sources", sources =>
            {
                sources.SetDescription("Where installed mods came from");
                sources.AddCommand<SourcesRecoverCommand>("recover")
                    .WithDescription("Fill in missing sources from the download history, mod.io and Nexus")
                    .WithExample("sources", "recover", "--game", "1086940");
            });

            config.AddCommand<ModUpdateCommand>("update")
                .WithDescription("Find newer files for a game's installed mods; --apply installs them in place")
                .WithExample("update", "--game", "1091500");

            config.AddCommand<FixNamesCommand>("fix-names")
                .WithDescription("Name installed mods that are listed under their bare mod number")
                .WithExample("fix-names", "--game", "1091500", "--apply");

            config.AddCommand<ListInstalledCommand>("installed")
                .WithDescription("List installed mods")
                .WithExample("installed")
                .WithExample("installed", "--game", "730");

            config.AddBranch("archives", archives =>
            {
                archives.SetDescription("Manage the archives mods were installed from");
                archives.AddCommand<ArchivesPruneCommand>("prune")
                    .WithDescription("Store each installed mod once: replace its archive with a record, and optionally delete the game's other archives")
                    .WithExample("archives", "prune", "--game", "1086940")
                    .WithExample("archives", "prune", "--game", "1086940", "--remove-unused", "--apply");
            });

            config.AddCommand<CoreModsCommand>("core-mods")
                .WithDescription("List the mods others rely on, and whether each has a release for a game update")
                .WithExample("core-mods", "--game", "1091500")
                .WithExample("core-mods", "--game", "1091500", "--since", "2026-10-22", "--game-version", "2.5")
                .WithExample("core-mods", "--game", "1091500", "--inventory", "mods.json", "--since", "2026-10-22");
            config.AddCommand<DependenciesCommand>("dependencies")
                .WithAlias("deps")
                .WithDescription("List what installed mods need and do not have")
                .WithExample("dependencies")
                .WithExample("dependencies", "--game", "1086940");

            // Game detection commands
            config.AddCommand<DetectCommand>("detect")
                .WithDescription("Resolve a game and show its module, engine and deployment roots")
                .WithExample("detect", "1091500")
                .WithExample("detect", "cyberpunk2077")
                .WithExample("detect", "/path/to/game/bin/x64");

            config.AddCommand<DetectGamesCommand>("detect-games")
                .WithDescription("Scan for installed Steam games")
                .WithExample("detect-games")
                .WithExample("detect-games", "--engines")
                .WithExample("detect-games", "--engines", "--verbose");

            config.AddCommand<DetectEngineCommand>("detect-engine")
                .WithDescription("Detect game engine for a specific game")
                .WithExample("detect-engine", "730")
                .WithExample("detect-engine", "/path/to/game", "--all");

            // Deployment commands
            config.AddCommand<DeployCommand>("deploy")
                .WithDescription("Deploy a game's enabled mods, in order")
                .WithExample("deploy", "--game", "1091500")
                .WithExample("deploy", "--game", "cyberpunk2077", "--method", "copy")
                .WithExample("deploy", "--game", "1091500", "--purge");

            config.AddCommand<EnableCommand>("enable")
                .WithDescription("Turn mods back on and redeploy")
                .WithExample("enable", "--game", "1091500", "my-mod", "other-mod")
                .WithExample("enable", "--game", "1091500", "--all");

            config.AddCommand<DisableCommand>("disable")
                .WithDescription("Turn mods off and redeploy; they stay installed and keep their place in the order")
                .WithExample("disable", "--game", "1091500", "my-mod")
                .WithExample("disable", "--game", "1091500", "--all");

            config.AddBranch("order", order =>
            {
                order.SetDescription("Inspect and change a game's install order and load order");

                order.AddCommand<OrderListCommand>("list")
                    .WithDescription("Show the install order and, for games that have one, the load order")
                    .WithExample("order", "list", "--game", "1091500")
                    .WithExample("order", "list", "--game", "1086940", "--load");

                order.AddCommand<OrderMoveCommand>("move")
                    .WithDescription("Move a mod in the install order, or with --load in the load order")
                    .WithExample("order", "move", "\"Better Tails\"", "--game", "1086940", "--load", "--after", "\"Female Dragonborn Reshaped\"")
                    .WithExample("order", "move", "my-mod", "--game", "1091500", "--to", "1")
                    .WithExample("order", "move", "#12", "--game", "1091500", "--bottom");

                order.AddCommand<OrderSetCommand>("set")
                    .WithDescription("Set the load order; the last mod wins")
                    .WithExample("order", "set", "--game", "1091500", "base-mod", "override-mod");
            });

            config.AddBranch("config", configBranch =>
            {
                configBranch.SetDescription("Read and change settings");

                configBranch.AddCommand<ConfigShowCommand>("show")
                    .WithDescription("Show the settings that can be changed here");

                configBranch.AddCommand<ConfigSetCommand>("set")
                    .WithDescription("Change a setting")
                    .WithExample("config", "set", "deployment.method", "copy")
                    .WithExample("config", "set", "deployment.fallback", "fail");
            });

            // Game module commands
            config.AddBranch("modules", modules =>
            {
                modules.SetDescription("Inspect the registered game modules");

                modules.AddCommand<ModulesListCommand>("list")
                    .WithDescription("List built-in and plugin-supplied game modules")
                    .WithExample("modules", "list")
                    .WithExample("modules", "list", "--verbose");
            });

            // Steam mod installer command
            config.AddCommand<SteamInstallCommand>("steam-install")
                .WithDescription("Install Steam game mods with dependency resolution")
                .WithExample("steam-install", "/path/to/game", "--manifest", "mods.json")
                .WithExample("steam-install", "/path/to/game", "--archive", "mod.zip")
                .WithExample("steam-install", "/path/to/game", "--manifest", "mods.json", "--dry-run");

            // Telemetry command group
            config.AddBranch("telemetry", telemetry =>
            {
                telemetry.SetDescription("Manage telemetry data");

                telemetry.AddCommand<TelemetrySummaryCommand>("summary")
                    .WithDescription("Show telemetry summary")
                    .WithExample("telemetry", "summary")
                    .WithExample("telemetry", "summary", "--days", "7");

                telemetry.AddCommand<TelemetryExportCommand>("export")
                    .WithDescription("Export telemetry data")
                    .WithExample("telemetry", "export", "--output", "./telemetry.json");

                telemetry.AddCommand<TelemetryClearCommand>("clear")
                    .WithDescription("Clear all telemetry data");
            });

            // Steam account (Modular's own SteamKit2 session) and depot manifests
            config.AddBranch("steam", steam =>
            {
                steam.SetDescription("Modular's own Steam login (separate from the Steam client)");
                steam.AddCommand<SteamLoginCommand>("login")
                    .WithDescription("Log in with account name + password; Steam Guard by app approval or code")
                    .WithExample("steam", "login")
                    .WithExample("steam", "login", "--user", "myaccount");
                steam.AddCommand<SteamStatusCommand>("status")
                    .WithDescription("Show the stored login; --check logs on to verify it");
                steam.AddCommand<SteamLogoutCommand>("logout")
                    .WithDescription("Remove the stored Steam login");
            });

            config.AddBranch("depot", depot =>
            {
                depot.SetDescription("Steam depot manifests: list, fetch, archive");
                depot.AddCommand<DepotListCommand>("list")
                    .WithDescription("List an app's depots and current manifests (needs steam login)")
                    .WithExample("depot", "list", "1091500");
                depot.AddCommand<DepotFetchCommand>("fetch")
                    .WithDescription("Download a depot manifest into Modular's archive (needs steam login)")
                    .WithExample("depot", "fetch", "1091500", "1091501")
                    .WithExample("depot", "fetch", "1091500", "1091501", "3524634124112875626");
                depot.AddCommand<DepotArchiveCommand>("archive")
                    .WithDescription("Copy manifests from Steam's depotcache into Modular's archive")
                    .WithExample("depot", "archive");
                depot.AddCommand<DepotStatusCommand>("status")
                    .WithDescription("Which build is really installed (checked against archived manifests, not the acf)")
                    .WithExample("depot", "status", "1091500")
                    .WithExample("depot", "status", "1091500", "--online", "--verify");
                depot.AddCommand<DepotDiffCommand>("diff")
                    .WithDescription("Files and download size between two archived manifests (offline)")
                    .WithExample("depot", "diff", "1091501", "3389237510439361019", "3524634124112875626");
                depot.AddCommand<DepotStageCommand>("stage")
                    .WithDescription("Download a build into a staging folder (game untouched); resumable")
                    .WithExample("depot", "stage", "1091500", "--to-branch", "2_31_old", "--dry-run")
                    .WithExample("depot", "stage", "1857090", "--manifest", "1857091=1228477902981854726");
                depot.AddCommand<DepotSwapCommand>("swap")
                    .WithDescription("Apply the staged build and pin it against Steam updates (Steam must be closed)")
                    .WithExample("depot", "swap", "1857090");
                depot.AddCommand<DepotPinCommand>("pin")
                    .WithDescription("Pin the installed build: update only on launch, optional official branch (Steam closed)")
                    .WithExample("depot", "pin", "1091500", "--branch", "2_31_old");
                depot.AddCommand<DepotUnpinCommand>("unpin")
                    .WithDescription("Restore Steam's update settings from before the pin (Steam closed)");
                depot.AddCommand<DepotLockCommand>("lock")
                    .WithDescription("Opt-in hard lock: make the pinned build's files unchangeable (asks for admin rights)")
                    .WithExample("depot", "lock", "107100");
                depot.AddCommand<DepotUnlockCommand>("unlock")
                    .WithDescription("Remove the hard lock; the pin stays");
                depot.AddCommand<DepotRenewCommand>("renew")
                    .WithDescription("After a new patch, re-claim the latest build for 'let Steam launch it' pins so Play keeps working (Steam closed)");
                depot.AddCommand<DepotShowCommand>("show")
                    .WithDescription("Summarize an archived manifest (offline)")
                    .WithExample("depot", "show", "1091501", "3524634124112875626");
            });

            // Switch mod pipeline commands
            config.AddBranch("switch", switchBranch =>
            {
                switchBranch.SetDescription("Manage Nintendo Switch mods for Yuzu-emulated games");

                switchBranch.AddCommand<SwitchScanCommand>("scan")
                    .WithDescription("Discover and catalogue Switch mods in a directory")
                    .WithExample("switch", "scan", "./mods")
                    .WithExample("switch", "scan", "--game", "0100F2C0115B6000");

                switchBranch.AddCommand<SwitchResolveCommand>("resolve")
                    .WithDescription("Resolve mod dependency graph and load order")
                    .WithExample("switch", "resolve", "--game", "0100F2C0115B6000");

                switchBranch.AddCommand<SwitchInstallCommand>("install")
                    .WithDescription("Install Switch mods into Yuzu's load directory")
                    .WithExample("switch", "install", "--game", "0100F2C0115B6000")
                    .WithExample("switch", "install", "--game", "0100F2C0115B6000", "--runner", "lutris");

                switchBranch.AddCommand<SwitchRemoveCommand>("remove")
                    .WithDescription("Remove installed Switch mods")
                    .WithExample("switch", "remove", "--game", "0100F2C0115B6000", "--mods", "MyMod");

                switchBranch.AddCommand<SwitchRollbackCommand>("rollback")
                    .WithDescription("Rollback Switch mods to pre-install snapshot")
                    .WithExample("switch", "rollback", "--game", "0100F2C0115B6000");

                switchBranch.AddCommand<SwitchStatusCommand>("status")
                    .WithDescription("Show installation status of Switch mods")
                    .WithExample("switch", "status", "--game", "0100F2C0115B6000");

                // Tears of the Kingdom: merge installer (TKMM v2.0.0-rc1 model)
                switchBranch.AddBranch("totk", totk =>
                {
                    totk.SetDescription("Tears of the Kingdom: merge mods into one output, as TKMM does");

                    totk.AddCommand<TotkConfigCommand>("config")
                        .WithExample("switch", "totk", "config", "keys", "~/.local/share/yuzu/keys")
                        .WithExample("switch", "totk", "config", "base-game", "~/Switch/TOTK.xci")
                        .WithExample("switch", "totk", "config", "--check");
                    totk.AddCommand<TotkInstallCommand>("install")
                        .WithExample("switch", "totk", "install", "./MyMod.zip");
                    totk.AddCommand<TotkUninstallCommand>("uninstall")
                        .WithExample("switch", "totk", "uninstall", "MyMod");
                    totk.AddCommand<TotkListCommand>("list");
                    totk.AddBranch("profile", profile =>
                    {
                        profile.SetDescription("List, create and select TotK profiles");
                        profile.AddCommand<TotkProfileListCommand>("list");
                        profile.AddCommand<TotkProfileCreateCommand>("create");
                        profile.AddCommand<TotkProfileSelectCommand>("select");
                        profile.AddCommand<TotkProfileAddCommand>("add");
                        profile.AddCommand<TotkProfileRemoveCommand>("remove");
                    });
                    totk.AddCommand<TotkOrderCommand>("order")
                        .WithExample("switch", "totk", "order", "MyMod", "1");
                    totk.AddCommand<TotkEnableCommand>("enable");
                    totk.AddCommand<TotkDisableCommand>("disable");
                    totk.AddCommand<TotkOptionCommand>("option")
                        .WithExample("switch", "totk", "option", "MyMod")
                        .WithExample("switch", "totk", "option", "MyMod", "Colour", "Blue", "--on");
                    totk.AddCommand<TotkMergeCommand>("merge")
                        .WithExample("switch", "totk", "merge", "--dry-run");
                    totk.AddCommand<TotkDeployCommand>("deploy");
                    totk.AddCommand<TotkExportSdCommand>("export-sd")
                        .WithExample("switch", "totk", "export-sd", "/run/media/me/SWITCH");
                });
            });
        });

        return app.Run(args);
    }
}
