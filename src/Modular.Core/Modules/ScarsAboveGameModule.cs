using Modular.Core.Archives;
using Modular.Core.Installers.Unreal;
using Modular.Sdk;
using Modular.Sdk.Archives;
using Modular.Sdk.Compatibility;
using Modular.Sdk.Installers;
using Modular.Sdk.Modules;

namespace Modular.Core.Modules;

/// <summary>
/// Game module for Scars Above (Steam AppID 1196090), an Unreal Engine 4 game whose project
/// folder is <c>ScarsAbove/</c>.
/// </summary>
/// <remarks>
/// Pak mods go to <c>ScarsAbove/Content/Paks/~mods/</c>; UE4SS, its Lua mods and 3DMigoto to
/// <c>ScarsAbove/Binaries/Win64/</c> (see <see cref="UnrealArchiveAnalyzer"/>). UE4SS loads
/// through a <c>dwmapi.dll</c> proxy, which under Proton needs a native-first override; the
/// deploy report gives the Steam launch option.
/// </remarks>
public sealed class ScarsAboveGameModule : GameModuleBase
{
    public const string ProjectFolder = "ScarsAbove";

    private const string Win64 = ProjectFolder + "/Binaries/Win64";

    private readonly IArchiveReaderFactory _archiveReaderFactory;

    public ScarsAboveGameModule(IArchiveReaderFactory? archiveReaderFactory = null)
    {
        _archiveReaderFactory = archiveReaderFactory ?? new ArchiveReaderFactory();
    }

    public override string ModuleId => "scarsabove";

    public override string DisplayName => "Scars Above";

    public override IReadOnlyList<string> GameIds { get; } = [Sdk.GameIds.ScarsAbove, "1196090"];

    public override IReadOnlyList<int> SteamAppIds { get; } = [1196090];

    protected override IReadOnlyList<string> PrimaryAnchors { get; } =
        [Win64 + "/Project-Win64-Shipping.exe", ProjectFolder + "/Content/Paks"];

    protected override IReadOnlyList<string> SupportingAnchors { get; } = ["ScarsAbove.exe"];

    public override IReadOnlyList<IModInstaller> GetInstallers() =>
        [new UnrealModInstaller(ModuleId, DisplayName, ProjectFolder, GameIds, _archiveReaderFactory)];

    /// <summary>The loaders other mods run through, and the code built against the game.</summary>
    public override IReadOnlyList<CoreModRule> GetCoreModRules() =>
    [
        new(Win64 + "/ue4ss/UE4SS.dll", CoreModRole.Loader, "UE4SS, the script loader Lua and Blueprint mods run through"),
        new(Win64 + "/UE4SS.dll", CoreModRole.Loader, "UE4SS, the script loader Lua and Blueprint mods run through"),
        new(Win64 + "/dwmapi.dll", CoreModRole.Loader, "UE4SS's proxy DLL"),
        new(Win64 + "/d3d11.dll", CoreModRole.Loader, "3DMigoto, which loads shader mods"),
    ];

    /// <summary>Code and Blueprint mods break on a game update; most paks of assets keep working.</summary>
    public override IReadOnlyList<string> GetUpdateSensitivePaths() =>
    [
        ProjectFolder + "/Binaries/**",
        ProjectFolder + "/Content/Paks/LogicMods/**",
        ProjectFolder + "/Content/Paks/~mods/**",
    ];

    /// <summary>What UE4SS and 3DMigoto write as they run.</summary>
    public override IReadOnlyList<string> GetGeneratedPaths() =>
    [
        Win64 + "/ue4ss/UE4SS.log",
        Win64 + "/UE4SS.log",
        Win64 + "/d3d11_log.txt",
    ];

    /// <summary>UE4SS mods and Blueprint mods without UE4SS, and shader fixes without 3DMigoto.</summary>
    public override IReadOnlyList<UnmetDependency> FindUnmetDependencies(GameInstallation installation)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var unmet = new List<UnmetDependency>();
        var win64 = Path.Combine(installation.InstallPath, ProjectFolder, "Binaries", "Win64");
        var hasUe4ss = File.Exists(Path.Combine(win64, "ue4ss", "UE4SS.dll")) || File.Exists(Path.Combine(win64, "UE4SS.dll"));

        if (!hasUe4ss)
        {
            var mods = Path.Combine(win64, "ue4ss", "Mods");
            if (Directory.Exists(mods))
            {
                foreach (var mod in Directory.EnumerateDirectories(mods).Order())
                {
                    if (File.Exists(Path.Combine(mod, "Scripts", "main.lua")) || File.Exists(Path.Combine(mod, "dlls", "main.dll")))
                        unmet.Add(new UnmetDependency(Path.GetFileName(mod), null, "UE4SS for Scars Above", "ue4ss"));
                }
            }
            var logicMods = Path.Combine(installation.InstallPath, ProjectFolder, "Content", "Paks", "LogicMods");
            if (Directory.Exists(logicMods))
            {
                foreach (var pak in Directory.EnumerateFiles(logicMods, "*.pak").Order())
                    unmet.Add(new UnmetDependency(Path.GetFileName(pak), null, "UE4SS for Scars Above (BPModLoaderMod loads Blueprint mods)", "ue4ss"));
            }
        }

        var hasMigoto = File.Exists(Path.Combine(win64, "d3d11.dll")) && File.Exists(Path.Combine(win64, "d3dx.ini"));
        if (!hasMigoto && Directory.Exists(Path.Combine(win64, "ShaderFixes")) &&
            Directory.EnumerateFiles(Path.Combine(win64, "ShaderFixes")).Any())
        {
            unmet.Add(new UnmetDependency("ShaderFixes", null, "3DMigoto (64-bit), which loads shader fixes", "3dmigoto"));
        }
        return unmet;
    }

    /// <summary>
    /// The mods UE4SS's own lists name (<c>Mods/mods.txt</c> as <c>Name : 1</c>, <c>Mods/mods.json</c>
    /// as <c>"mod_name"</c>), in the staged mod (UE4SS's own package) and in the game folder.
    /// </summary>
    private static HashSet<string> ListedUe4ssMods(GameInstallation installation, StagedMod stagedMod)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lists = new List<string>
        {
            Path.Combine(installation.InstallPath, ProjectFolder, "Binaries", "Win64", "ue4ss", "Mods", "mods.txt"),
            Path.Combine(installation.InstallPath, ProjectFolder, "Binaries", "Win64", "ue4ss", "Mods", "mods.json"),
        };
        lists.AddRange(stagedMod.Files
            .Select(f => f.RelativePath.Replace('\\', '/'))
            .Where(p => p.EndsWith("/ue4ss/Mods/mods.txt", StringComparison.OrdinalIgnoreCase) ||
                        p.EndsWith("/ue4ss/Mods/mods.json", StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.Combine(stagedMod.StagingPath, ModRoots.Game, p)));

        foreach (var list in lists.Where(File.Exists))
        {
            var text = File.ReadAllText(list);
            if (list.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, "\"mod_name\"\\s*:\\s*\"([^\"]+)\""))
                    names.Add(m.Groups[1].Value);
            }
            else
            {
                foreach (var line in text.Split('\n'))
                {
                    var colon = line.IndexOf(':');
                    if (colon > 0 && !line.TrimStart().StartsWith(';'))
                        names.Add(line[..colon].Trim());
                }
            }
        }
        return names;
    }

    /// <summary>
    /// Warns when a staged pak replaces assets another installed pak already replaces (only the
    /// one loading last takes effect), and when a UE4SS mod has no <c>enabled.txt</c>.
    /// </summary>
    public override IReadOnlyList<ModDiagnostic> ValidateStaged(GameInstallation installation, StagedMod stagedMod)
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(stagedMod);
        var diagnostics = new List<ModDiagnostic>();
        var modsPaks = Path.Combine(installation.InstallPath, ProjectFolder, "Content", "Paks", "~mods");
        HashSet<string>? listed = null;

        foreach (var file in stagedMod.Files)
        {
            var path = file.RelativePath.Replace('\\', '/');
            if (path.StartsWith(ProjectFolder + "/Content/Paks/~mods/", StringComparison.OrdinalIgnoreCase) &&
                path.EndsWith(".pak", StringComparison.OrdinalIgnoreCase))
            {
                var staged = Path.Combine(stagedMod.StagingPath, file.RootName, path);
                if (UnrealPakIndex.Read(staged)?.ToHashSet(StringComparer.OrdinalIgnoreCase) is not { Count: > 0 } assets ||
                    !Directory.Exists(modsPaks))
                {
                    continue;
                }
                foreach (var other in Directory.EnumerateFiles(modsPaks, "*.pak", SearchOption.AllDirectories))
                {
                    if (string.Equals(Path.GetFileName(other), Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))
                        continue;
                    var shared = UnrealPakIndex.Read(other)?.Count(assets.Contains) ?? 0;
                    if (shared > 0)
                    {
                        diagnostics.Add(ModDiagnostic.Warning("unreal.pak_overlap",
                            $"{Path.GetFileName(path)} and {Path.GetFileName(other)} both replace {shared} game file(s); " +
                            "only the pak that loads last (later in name order) takes effect for those.", path));
                    }
                }
            }

            var segments = path.Split('/');
            if (path.StartsWith(Win64 + "/ue4ss/Mods/", StringComparison.OrdinalIgnoreCase) && segments.Length > 6 &&
                path.EndsWith("/Scripts/main.lua", StringComparison.OrdinalIgnoreCase))
            {
                var modDir = string.Join('/', segments.Take(6));
                var enabled = stagedMod.Files.Any(f => string.Equals(f.RelativePath.Replace('\\', '/'), modDir + "/enabled.txt", StringComparison.OrdinalIgnoreCase));
                listed ??= ListedUe4ssMods(installation, stagedMod);
                if (!enabled && !listed.Contains(segments[5]))
                {
                    diagnostics.Add(ModDiagnostic.Warning("unreal.ue4ss_not_enabled",
                        $"{segments[5]} has no enabled.txt, so UE4SS only loads it if ue4ss/Mods/mods.txt lists it as \"{segments[5]} : 1\".", path));
                }
            }
        }
        return diagnostics;
    }
}
