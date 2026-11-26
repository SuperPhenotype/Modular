using Modular.Core.Archives;
using Modular.Core.Installers.BepInEx;
using Modular.Sdk;
using Modular.Sdk.Archives;
using Modular.Sdk.Compatibility;
using Modular.Sdk.Installers;
using Modular.Sdk.Modules;

namespace Modular.Core.Modules;

/// <summary>
/// Game module for V Rising (Steam AppID 1604030), a Unity IL2CPP game modded through
/// BepInEx 6 (the "BepInExPack V Rising" build) and, for textures, 3DMigoto.
/// </summary>
/// <remarks>
/// <para>
/// Plugins go to <c>BepInEx/plugins/</c> (see <see cref="BepInExArchiveAnalyzer"/>).
/// BepInEx is the required framework: Modular installs the pack the first time a V Rising mod
/// is installed. The pack learns the game's Unity version at first launch and downloads the
/// matching base libraries, so one pinned pack keeps working across game patches; that first
/// launch needs a connection and takes longer while BepInEx builds its interop assemblies.
/// </para>
/// <para>
/// BepInEx loads through a <c>winhttp.dll</c> proxy, and 3DMigoto through <c>d3d11.dll</c>;
/// under Proton both need a native-first override, which the deploy report gives as a Steam
/// launch option.
/// </para>
/// </remarks>
public sealed class VRisingGameModule : GameModuleBase
{
    public const string DataFolder = "VRising_Data";

    /// <summary>BepInExPack V Rising, as Thunderstore publishes it (the build V Rising mods target).</summary>
    public static readonly RequiredFramework BepInExPack = new(
        Id: "bepinexpack-vrising",
        DisplayName: "BepInExPack V Rising",
        Version: "1.733.2",
        DownloadUrl: "https://thunderstore.io/package/download/BepInEx/BepInExPack_V_Rising/1.733.2/",
        Sha256: "eabfb53d80bed427ddbd1ecf8af4dcd6e82e152809d44ab3218d0a09984f491c",
        FileName: "BepInExPack_V_Rising-1.733.2.zip",
        PresencePath: "BepInEx/core/BepInEx.Unity.IL2CPP.dll");

    private readonly IArchiveReaderFactory _archiveReaderFactory;
    private readonly RequiredFramework _loader;

    public VRisingGameModule(IArchiveReaderFactory? archiveReaderFactory = null, RequiredFramework? loader = null)
    {
        _archiveReaderFactory = archiveReaderFactory ?? new ArchiveReaderFactory();
        _loader = loader ?? BepInExPack;
    }

    public override string ModuleId => "vrising";

    public override string DisplayName => "V Rising";

    public override IReadOnlyList<string> GameIds { get; } = [Sdk.GameIds.VRising, "1604030"];

    public override IReadOnlyList<int> SteamAppIds { get; } = [1604030];

    protected override IReadOnlyList<string> PrimaryAnchors { get; } = ["VRising.exe", DataFolder, "GameAssembly.dll"];

    /// <summary>The dedicated server (its own Steam app) has the same data layout; its mods are a server's.</summary>
    protected override IReadOnlyList<string> RejectingAnchors { get; } = ["VRisingServer.exe"];

    public override IReadOnlyList<IModInstaller> GetInstallers() =>
        [new BepInExModInstaller(ModuleId, DisplayName, DataFolder, GameIds, _archiveReaderFactory)];

    public override IReadOnlyList<RequiredFramework> GetRequiredFrameworks() => [_loader];

    public override IReadOnlyList<CoreModRule> GetCoreModRules() =>
    [
        new("winhttp.dll", CoreModRole.Loader, "BepInEx's proxy DLL"),
        new("BepInEx/core/*.dll", CoreModRole.Loader, "BepInEx, the plugin loader"),
        new("BepInEx/plugins/**/*.dll", CoreModRole.NativeCode, "BepInEx plugin, built against the game's code"),
        new("d3d11.dll", CoreModRole.Loader, "3DMigoto, which loads texture mods"),
    ];

    public override IReadOnlyList<string> GetUpdateSensitivePaths() =>
    [
        "BepInEx/plugins/**",
        "BepInEx/patchers/**",
        DataFolder + "/**",
    ];

    /// <summary>What BepInEx builds and writes as it runs.</summary>
    public override IReadOnlyList<string> GetGeneratedPaths() =>
    [
        "BepInEx/interop/**",
        "BepInEx/unity-libs/**",
        "BepInEx/cache/**",
        "BepInEx/LogOutput.log",
        "d3d11_log.txt",
    ];

    /// <summary>Plugins with no BepInEx to load them; texture mods with no 3DMigoto.</summary>
    public override IReadOnlyList<UnmetDependency> FindUnmetDependencies(GameInstallation installation)
    {
        ArgumentNullException.ThrowIfNull(installation);
        var unmet = new List<UnmetDependency>();
        var root = installation.InstallPath;

        var plugins = Path.Combine(root, "BepInEx", "plugins");
        if (!File.Exists(Path.Combine(root, _loader.PresencePath)) && Directory.Exists(plugins))
        {
            foreach (var dll in Directory.EnumerateFiles(plugins, "*.dll", SearchOption.AllDirectories).Order())
                unmet.Add(new UnmetDependency(Path.GetFileName(dll), Path.GetRelativePath(root, dll), _loader.DisplayName, _loader.Id));
        }

        var migotoMods = Path.Combine(root, "Mods");
        var hasMigoto = File.Exists(Path.Combine(root, "d3d11.dll")) && File.Exists(Path.Combine(root, "d3dx.ini"));
        if (!hasMigoto && Directory.Exists(migotoMods) &&
            Directory.EnumerateFiles(migotoMods, "*.ini", SearchOption.AllDirectories).Any())
        {
            unmet.Add(new UnmetDependency("Mods", "Mods", "3DMigoto (64-bit), which loads texture mods", "3dmigoto"));
        }
        return unmet;
    }
}
