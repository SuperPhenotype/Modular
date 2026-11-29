# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

Modular is an extensible mod manager for downloading, organizing, and managing game modifications from multiple repositories (NexusMods, GameBanana, extensible via plugins). It provides both a CLI (Spectre.Console) and GUI (Avalonia 11.3) interface, built on .NET 9.0 / C# 12.

## Build & Test Commands

```bash
# Build all projects (Debug)
make build                    # or: dotnet build Modular.sln

# Build individual projects
make build-cli                # CLI only
make build-gui                # GUI only
make build-core               # Core library only

# Run all tests
make test                     # or: dotnet test Modular.sln

# Run specific test project
make test-core                # dotnet test tests/Modular.Core.Tests/
make test-http                # dotnet test tests/Modular.FluentHttp.Tests/
make test-switch              # dotnet test tests/Modular.Switch.Tests/

# Run a single test
dotnet test --filter "FullyQualifiedName~TestClassName.TestMethodName"

# Run CLI/GUI directly (dev mode)
dotnet run --project src/Modular.Cli/Modular.Cli.csproj -- --help
make run-gui

# Release build + install CLI to ~/.local/bin/
make install

# Clean
make clean

# Build example plugin
make plugin-example
make plugin-install            # Install to ~/.config/Modular/plugins/
```

## Architecture

Five-layer plugin-based design with this dependency flow:

```
GUI (Modular.Gui)    ──┐
CLI (Modular.Cli)    ──┤──> Core (Modular.Core) ──> FluentHttp (Modular.FluentHttp)
                       │         │
                       └─────────┴──> SDK (Modular.Sdk)
```

- **SDK** (`src/Modular.Sdk/`) — Stable plugin contracts with zero Core dependencies. Defines `IModBackend`, `IMetadataEnricher`, `IModInstaller`, `IUiExtension`, `IPluginMetadata`. Plugins reference only this.
- **Core** (`src/Modular.Core/`) — Business logic: backend implementations, plugin loading, authentication, dependency resolution, rate limiting, downloads, installers, configuration.
- **FluentHttp** (`src/Modular.FluentHttp/`) — Custom fluent HTTP client with middleware filter pipeline, retry policies, and rate limiter integration.
- **CLI** (`src/Modular.Cli/`) — Command-line interface using Spectre.Console.Cli with 18+ commands in `Commands/`.
- **GUI** (`src/Modular.Gui/`) — Avalonia 11.3 desktop app with MVVM (CommunityToolkit.Mvvm). Under gamescope (Steam Game Mode) every window must cover the display: `Services/Gamescope.cs` sizes windows and sets the UI scale, and dialogs go through `Services/ModalDialog.cs` (a window on the desktop, an in-window panel under gamescope) — never `new Window` for a dialog.

### Key Subsystems in Core

- **Backends** (`Backends/`) — `NexusModsBackend`, `GameBananaBackend` and `ModIoBackend` implement `IModBackend`. mod.io games are numeric ids (BG3 is 6715) and every request goes to the game's `g-{id}.modapi.io` host; see `docs/MODIO-API-GUIDE.md`. `BackendRegistry` manages registration with case-insensitive ID lookup.
- **Plugins** (`Plugins/`) — `AssemblyLoadContext`-based isolation with MEF composition. Discovers plugins from `~/.config/Modular/plugins/` via `plugin.json` manifests. `ErrorBoundary` isolates plugin failures (permissive/strict policies).
- **Dependencies** (`Dependencies/`) — PubGrub-inspired semantic version solver (`GreedyDependencyResolver`), file conflict detection (`FileConflictIndex`), operation DAG (`OperationGraph`).
- **Authentication** (`Authentication/`) — NexusMods WebSocket-based browser SSO flow.
- **Rate Limiting** (`RateLimiting/`) — Thread-safe `NexusRateLimiter` parses `x-rl-*` response headers. Dual-tier: 20K daily, 500 hourly.
- **Installers** (`Installers/`) — `FomodInstaller`, `BepInExInstaller`, `LooseFileInstaller` with confidence-based detection.
- **Required frameworks** — a module's `GetRequiredFrameworks()` names loaders its mods need (pinned URL + SHA-256). `ModInstallationService` downloads one via `FrameworkProvisioner` and installs it as an ordinary mod the first time a mod for that game is installed. `IGameModule.AfterDeploymentChanged` runs after every deploy and purge.
- **Installed mods** (`Deployment/InstalledModsService.cs`) — the one place a game's mods are listed by name (`NameOf`: display name, else id), enabled/disabled (unknown ids change nothing, already-set ones are skipped, one redeploy) and removed. The game page, the Mod Manager's Installed tab and `modular enable|disable|installed` all call it; add new mod operations here, not in a view model. Every write to a game's mod set raises the static `GameModRepository.Changed` (game key); GUI lists subscribe through `Services/DispatcherReload` (debounced, retried while busy) so they never go stale after a change made elsewhere. A mod named after its archive (installed from Downloads) gets the name the file carries, including Nexus' current `Name <id> <version> <date> <code>` format; `fix-names` repairs older records.
- **Game registry** (`Games/`, schema v12 `game_install`) — one row per installation from any source (`GameSource`: Steam, SteamShortcut, Manual, later GOG/Epic/Itch/Emulator), with game key, build, present flag and first/last seen. `GameReconciler` (pure) diffs sources' records against it (Added, Removed, Returned, Moved, Renamed, Updated, InstallFinished); a source that couldn't be read leaves its rows alone. `GameLibraryService` refreshes from Steam's manifests and `shortcuts.vdf` and, while a front end is open, watches them read-only (debounced) and raises `Changed`; no daemon, nothing at login. Games tab and `modular detect-games` use it.
- **Profiles** (`Profiles/GameProfileService.cs`, schema v11 `profile`/`active_profile`) — a profile is a named pointer to a snapshot (snapshots are the history, profiles the named loadouts). Switching saves the current mod set as a new snapshot the profile being left then points at, restores the target's snapshot (one deploy), and reports when its build stamp differs; `GameVersionSwitcher` (Core) does the version switch, also used by the GUI's Versions panel; `DepotVersionService.CheckHeldGamesAsync` is the one held-game check (newer build, stale claim renewed, branch offer) the Games tab, Versions panel and `depot renew` share. Snapshots record `game_key`, so an empty mod set restores as "no mods". A staged tree a profile's snapshot still lists survives uninstall (`GameModRepository.IsStagingKeptByProfileAsync`); a profile's snapshot can't be deleted. Mods are shared between profiles (an update applies to all). GUI: Settings → Profiles (game picker over the registry's games that have mods; `SettingsProfilesViewModel`); Snapshots → Make profile. CLI: `modular profile list|create|switch|save|attach|rename|delete --game`.
- **Fallout 4** (`Installers/Fallout4/`, `Modules/Fallout4GameModule.cs`) — mods go into `Data/` (the data root is the shallowest folder holding a plugin, `.ba2` or a data folder like `meshes/`/`F4SE/`; side-by-side variants are refused); FOMOD runs with `Data/` as its base (`Fallout4FomodInstaller`, priority 101). F4SE, ENB/ReShade and `Root/` go beside `Fallout4.exe`, and F4SE's loader is also deployed as `Fallout4Launcher.exe` so Steam starts F4SE. F4SE is Nexus-only (42147), so it is not a required framework; missing F4SE and missing masters are reported by `FindUnmetDependencies`. Load order is `plugins.txt` in the prefix's `AppData/Local/Fallout4` (External; base game, DLC and `Fallout4.ccc` plugins are implicit and locked; Modular's additions recorded in `plugins.modular.json`). `AfterDeploymentChanged` sets `Fallout4Custom.ini` archive invalidation, and `bEnableFileSelection` in `Fallout4Prefs.ini` once the game has created it.
- **Unreal Engine 4 games** (`Installers/Unreal/`) — `UnrealArchiveAnalyzer` takes the project folder name: paks (+ `.utoc`/`.ucas`/`.sig`) to `Content/Paks/~mods/`, `LogicMods/` paks to `Content/Paks/LogicMods/`, UE4SS (the folder with `UE4SS.dll`) and 64-bit 3DMigoto to `Binaries/Win64/`, UE4SS Lua/C++ mods to `Binaries/Win64/ue4ss/Mods/<name>/`. Paks in one archive that list the same assets (`UnrealPakIndex` reads pak v3–11 indexes) are versions: the user picks one. Injector tools (UUU) are refused. Used by **Scars Above** (`ScarsAboveGameModule`, project `ScarsAbove`).
- **BepInEx (Unity) games** (`Installers/BepInEx/`) — `BepInExArchiveAnalyzer` takes the `<Name>_Data` folder: a BepInEx pack (has `BepInEx/core/`) to the game folder minus Thunderstore metadata, `BepInEx/`- and data-folder-rooted paths kept, `plugins/`/`config/`/`patchers/` under `BepInEx/`, bare DLLs to `BepInEx/plugins/`, 64-bit 3DMigoto and its `Mods/` to the game folder; x32/x86 folders skipped. Used by **V Rising** (`VRisingGameModule`), whose required framework is BepInExPack V Rising 1.733.2 from Thunderstore (it fetches Unity base libs for the game's Unity version on first launch).
- **Enshrouded** (`Installers/Enshrouded/`, `Modules/EnshroudedGameModule.cs`) — mods are EML folders (`mods/<id>/mod.json`); EML v0.2.0 (`dbghelp.dll`) is the required framework. EML rebuilds `enshrouded.kfc` from `enshrouded.kfc.bak` on every launch, so once EML is gone `EnshroudedKfc` restores the backup (only when its version tag matches). One manifest EML cannot read stops all mods loading, so `ValidateStaged` rejects them.

### Switch (`src/Modular.Switch/`)

- `SwitchInstallRouting` picks each title's installer. Most titles use `SwitchModInstaller` (one LayeredFS folder per mod).
- Tears of the Kingdom (`Totk/`, TitleID `0100F2C0115B6000`) merges mods into one output, a port of TKMM v2.0.0-rc1 on TkSharp. See `docs/switch-totk-merge.md`.
- TkSharp is the `lib/TkSharp` submodule (`git submodule update --init`): SuperPhenotype/TkSharp, branch `modular/rc1-sharpcompress-0.50` = 797e76ec + SharpCompress 0.50 patches. Follow rc1 only; never backport from later TKMM/TkSharp; don't edit `lib/TkSharp` without the user's say-so.
- TkSharp has process-wide, non-thread-safe state: one `TotkMergeService` per process, one operation at a time; tests touching it use the `TkSharp` xUnit collection.

### Legacy Code

`NexusModsService` and `GameBananaService` in `src/Modular.Core/Services/` are `[Obsolete]`. Use the backend abstraction (`NexusModsBackend`, `GameBananaBackend`) instead.

## Code Style

- C# 12 / .NET 9.0, implicit usings, file-scoped namespaces
- 4-space indentation
- `PascalCase` for types and public members, `_camelCase` for private fields
- Nullable reference types enabled (`<Nullable>enable</Nullable>`)
- Warnings treated as errors (`<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`)
- Async methods take `CancellationToken`, long operations use `IProgress<T>`

## Environment Variables

- `NEXUS_API_KEY` — NexusMods API key (alternative to SSO)
- `GB_USER_ID` — GameBanana user ID
- `MODIO_ACCESS_TOKEN` — mod.io OAuth token (subscriptions); `MODIO_API_KEY` — mod.io read-only API key

## Configuration

- Config file: `~/.config/Modular/config.json`
- Plugins directory: `~/.config/Modular/plugins/`
- Default download path: `~/Mods`
- Downloads are laid out `<mods>/<backend>/<game>/<mod>` (`ModLibraryLayout`); `ModLibraryMigrator` moves older layouts, driven by Library → Re-organize and `modular rename`
- Released archives come back on demand: `ArchiveReacquirer` downloads the file a `.modular.json` record names (hub, mod, file id) to its old path and keeps it only if its SHA-256 matches; `SnapshotManager.Reacquirer` uses it for restores and profile switches, so a mod isn't tied to the installation it was first staged for
- Mods are stored once: the staged tree is a mod's copy, so a staged install deletes an archive in Modular's folders and leaves `<archive>.modular.json` (`ArchiveRelease`: source, declared dependencies, size, SHA-256, MD5). Archives from elsewhere (Downloads) are left alone. `keep_installed_archives` turns this off; `modular archives prune --game <key> [--remove-unused] [--apply]` (`ArchivePruner`) applies it to existing archives
