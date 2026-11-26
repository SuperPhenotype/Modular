using System.Text;
using FluentAssertions;
using Modular.Core.Installers.Unreal;
using Modular.Sdk.Archives;
using Modular.Sdk.Installers;
using Xunit;

namespace Modular.Core.Tests.Unreal;

public sealed class UnrealPakIndexTests
{
    private static void FString(BinaryWriter w, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s + "\0");
        w.Write(bytes.Length);
        w.Write(bytes);
    }

    /// <summary>A version 9 pak: no file data, just an index and a footer.</summary>
    private static byte[] MakeV9(string mount, params string[] names)
    {
        var index = new MemoryStream();
        var w = new BinaryWriter(index);
        FString(w, mount);
        w.Write(names.Length);
        foreach (var name in names)
        {
            FString(w, name);
            w.Write(0L); w.Write(0L); w.Write(0L); // offset, size, uncompressed size
            w.Write(0u); // no compression
            w.Write(new byte[20]); // hash
            w.Write((byte)0); // flags
            w.Write(0u); // compression block size
        }

        var pak = new MemoryStream();
        var p = new BinaryWriter(pak);
        p.Write(new byte[64]); // "file data"
        var indexOffset = pak.Position;
        p.Write(index.ToArray());
        p.Write(new byte[16]); // encryption key GUID
        p.Write((byte)0); // index not encrypted
        p.Write(0x5A6F12E1u);
        p.Write(9);
        p.Write(indexOffset);
        p.Write(index.Length);
        p.Write(new byte[20]); // index hash
        p.Write((byte)0); // frozen index
        p.Write(new byte[5 * 32]); // compression method names
        return pak.ToArray();
    }

    [Fact]
    public void ReadsAssetPathsWithTheMountPoint() =>
        UnrealPakIndex.Read(new MemoryStream(MakeV9("../../../Game/Content/", "UI/A.uasset", "UI/A.uexp")))
            .Should().Equal("Game/Content/UI/A.uasset", "Game/Content/UI/A.uexp");

    [Fact]
    public void NotAPak_IsNull() =>
        UnrealPakIndex.Read(new MemoryStream(new byte[4096])).Should().BeNull();
}

public sealed class UnrealArchiveAnalyzerTests
{
    private readonly UnrealArchiveAnalyzer _analyzer = new("Game");

    private static List<ArchiveEntry> Entries(params string[] paths) =>
        paths.Select(p => new ArchiveEntry { FullName = p, Name = Path.GetFileName(p), Length = 10 }).ToList();

    private static Dictionary<string, string> Routes(UnrealInstallLayout layout) =>
        layout.FileRoutes.ToDictionary(r => r.Key, r => r.Value.Destination);

    [Fact]
    public void Paks_GoToModsWithTheirCompanions_LogicModsApart()
    {
        var layout = _analyzer.Analyze(Entries("Wrap/Cool_P.pak", "Wrap/Cool_P.utoc", "Wrap/Cool_P.ucas", "LogicMods/Bp.pak", "readme.txt"));
        Routes(layout).Should().Equal(new Dictionary<string, string>
        {
            ["Wrap/Cool_P.pak"] = "Game/Content/Paks/~mods/Cool_P.pak",
            ["Wrap/Cool_P.utoc"] = "Game/Content/Paks/~mods/Cool_P.utoc",
            ["Wrap/Cool_P.ucas"] = "Game/Content/Paks/~mods/Cool_P.ucas",
            ["LogicMods/Bp.pak"] = "Game/Content/Paks/LogicMods/Bp.pak",
        });
        layout.SkippedFiles.Should().Equal("readme.txt");
    }

    [Fact]
    public void PaksReplacingTheSameAssets_AreVersionsToChooseFrom()
    {
        var assets = new Dictionary<string, string[]>
        {
            ["Mod/Body_A_P.pak"] = ["Game/Content/Body.uasset"],
            ["Mod/Body_B_P.pak"] = ["Game/Content/Body.uasset", "Game/Content/Pack.uasset"],
            ["Mod/Extra_P.pak"] = ["Game/Content/Other.uasset"],
        };
        var entries = Entries([.. assets.Keys]);

        var layout = _analyzer.Analyze(entries, e => assets[e.FullName], new Dictionary<string, string> { ["Body_A_P.pak"] = "Body_B_P.pak" });

        layout.Choices.Should().ContainSingle().Which.Options.Select(o => o.Id).Should().Equal("Body_A_P.pak", "Body_B_P.pak");
        layout.Choices[0].IsResolved.Should().BeTrue();
        Routes(layout).Values.Should().BeEquivalentTo("Game/Content/Paks/~mods/Body_B_P.pak", "Game/Content/Paks/~mods/Extra_P.pak");
    }

    [Fact]
    public void Ue4ss3_AndItsBundledMods_GoToWin64()
    {
        var layout = _analyzer.Analyze(Entries("dwmapi.dll", "ue4ss/UE4SS.dll", "ue4ss/Mods/mods.txt", "ue4ss/Mods/Keybinds/Scripts/main.lua"));
        layout.IsUe4ss.Should().BeTrue();
        Routes(layout).Values.Should().BeEquivalentTo(
            "Game/Binaries/Win64/dwmapi.dll", "Game/Binaries/Win64/ue4ss/UE4SS.dll",
            "Game/Binaries/Win64/ue4ss/Mods/mods.txt", "Game/Binaries/Win64/ue4ss/Mods/Keybinds/Scripts/main.lua");
    }

    [Fact]
    public void Ue4ssLuaMod_GoesToUe4ssMods()
    {
        Routes(_analyzer.Analyze(Entries("ToggleWalk/enabled.txt", "ToggleWalk/Scripts/main.lua"))).Values.Should().BeEquivalentTo(
            "Game/Binaries/Win64/ue4ss/Mods/ToggleWalk/enabled.txt", "Game/Binaries/Win64/ue4ss/Mods/ToggleWalk/Scripts/main.lua");
    }

    [Fact]
    public void Migoto_64BitOnly()
    {
        var layout = _analyzer.Analyze(Entries(
            "x32/d3dx.ini", "x32/d3d11.dll", "x32/ShaderFixes/a.hlsl", "x64/d3dx.ini", "x64/d3d11.dll", "x64/ShaderFixes/a.hlsl", "loader/x64/Loader.exe"));
        Routes(layout).Values.Should().BeEquivalentTo(
            "Game/Binaries/Win64/d3dx.ini", "Game/Binaries/Win64/d3d11.dll", "Game/Binaries/Win64/ShaderFixes/a.hlsl");
    }

    [Fact]
    public void ShaderFixPackage_GoesBesideMigoto() =>
        Routes(_analyzer.Analyze(Entries("ShaderFixes/abc-ps_replace.txt", "ShaderCache/abc-ps.txt"))).Values.Should().BeEquivalentTo(
            "Game/Binaries/Win64/ShaderFixes/abc-ps_replace.txt", "Game/Binaries/Win64/ShaderCache/abc-ps.txt");

    [Fact]
    public void ProjectFolderLayout_KeepsItsPlace() =>
        Routes(_analyzer.Analyze(Entries("Mod/Game/Content/Movies/intro.mp4"))).Values.Should().Equal("Game/Content/Movies/intro.mp4");

    [Fact]
    public void InjectorTool_IsRefused()
    {
        var layout = _analyzer.Analyze(Entries("Unlocker/UuuClient.exe", "Unlocker/UniversalUE4Unlocker.dll"));
        layout.CanHandle.Should().BeFalse();
        layout.Refusal.Should().Contain("run yourself");
    }
}

public sealed class ScarsAboveGameModuleTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("scars-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static Modular.Sdk.Modules.StagedFile File(string path) => new() { RootName = "game", RelativePath = path };

    [Fact]
    public void Ue4ssMod_WithoutEnabledTxt_WarnsUnlessModsTxtListsIt()
    {
        var game = Path.Combine(_root, "game");
        var staging = Path.Combine(_root, "staging");
        const string mods = "ScarsAbove/Binaries/Win64/ue4ss/Mods/";
        var list = Path.Combine(staging, "game", mods, "mods.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(list)!);
        System.IO.File.WriteAllText(list, "Keybinds : 1\n; comment : 1\n");
        var staged = new Modular.Sdk.Modules.StagedMod
        {
            StagingPath = staging,
            Files = [File(mods + "mods.txt"), File(mods + "Keybinds/Scripts/main.lua"), File(mods + "Other/Scripts/main.lua")],
        };

        var diagnostics = new Modular.Core.Modules.ScarsAboveGameModule()
            .ValidateStaged(new Modular.Sdk.Modules.GameInstallation { InstallPath = game }, staged);

        diagnostics.Should().ContainSingle().Which.Message.Should().StartWith("Other has no enabled.txt");
    }
}
