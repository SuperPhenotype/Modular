using FluentAssertions;
using Modular.Core.Installers.BepInEx;
using Modular.Sdk.Archives;
using Xunit;

namespace Modular.Core.Tests.BepInEx;

public sealed class BepInExArchiveAnalyzerTests
{
    private readonly BepInExArchiveAnalyzer _analyzer = new("Game_Data");

    private static List<ArchiveEntry> Entries(params string[] paths) =>
        paths.Select(p => new ArchiveEntry { FullName = p, Name = Path.GetFileName(p), Length = 10 }).ToList();

    private static Dictionary<string, string> Routes(BepInExInstallLayout layout) =>
        layout.FileRoutes.ToDictionary(r => r.Key, r => r.Value.Destination);

    [Fact]
    public void ThunderstorePack_GoesToTheGameFolder_WithoutPackageFiles()
    {
        var layout = _analyzer.Analyze(Entries(
            "Pack/winhttp.dll", "Pack/doorstop_config.ini", "Pack/BepInEx/core/BepInEx.Core.dll", "Pack/BepInEx/config/BepInEx.cfg",
            "Pack/changelog.txt", "manifest.json", "icon.png", "README.md"));
        layout.IsBepInEx.Should().BeTrue();
        Routes(layout).Values.Should().BeEquivalentTo(
            "winhttp.dll", "doorstop_config.ini", "BepInEx/core/BepInEx.Core.dll", "BepInEx/config/BepInEx.cfg");
    }

    [Fact]
    public void BarePlugin_GoesToPlugins_ReadmeLeftOut()
    {
        var layout = _analyzer.Analyze(Entries("MapMarkers.dll", "README.md", "LICENSE"));
        Routes(layout).Values.Should().Equal("BepInEx/plugins/MapMarkers.dll");
        layout.SkippedFiles.Should().BeEquivalentTo("README.md", "LICENSE");
    }

    [Fact]
    public void PluginsFolder_AndConfig_GoUnderBepInEx() =>
        Routes(_analyzer.Analyze(Entries("Wrap/plugins/A/A.dll", "Wrap/config/a.cfg"))).Values.Should().BeEquivalentTo(
            "BepInEx/plugins/A/A.dll", "BepInEx/config/a.cfg");

    [Fact]
    public void GameRootLayout_KeepsItsPlace()
    {
        Routes(_analyzer.Analyze(Entries(@"BepInEx\plugins\X\X.dll", @"Game_Data\StreamingAssets\abc", "vortex_override_instructions.json")))
            .Values.Should().BeEquivalentTo("BepInEx/plugins/X/X.dll", "Game_Data/StreamingAssets/abc");
    }

    [Fact]
    public void PluginsInSiblingFolders_KeepTheirFolders() =>
        Routes(_analyzer.Analyze(Entries("A/a.dll", "B/b.dll", "B/data.json"))).Values.Should().BeEquivalentTo(
            "BepInEx/plugins/A/a.dll", "BepInEx/plugins/B/b.dll", "BepInEx/plugins/B/data.json");

    [Fact]
    public void MigotoTextureMod_GoesToTheGameFolder()
    {
        var layout = _analyzer.Analyze(Entries("full nude/d3d11.dll", "full nude/d3dx.ini", "full nude/Mods/0/0.ini", "full nude/Mods/0/a.dds"));
        Routes(layout).Values.Should().BeEquivalentTo("d3d11.dll", "d3dx.ini", "Mods/0/0.ini", "Mods/0/a.dds");
    }

    [Fact]
    public void Migoto_32BitLeftOut()
    {
        var layout = _analyzer.Analyze(Entries("x32/d3dx.ini", "x32/d3d11.dll", "x64/d3dx.ini", "x64/d3d11.dll"));
        Routes(layout).Values.Should().BeEquivalentTo("d3dx.ini", "d3d11.dll");
        layout.SkippedFiles.Should().BeEquivalentTo("x32/d3dx.ini", "x32/d3d11.dll");
    }

    [Fact]
    public void Program_IsRefused()
    {
        var layout = _analyzer.Analyze(Entries("Installer/BepInExInstaller.exe", "Installer/readme.txt"));
        layout.CanHandle.Should().BeFalse();
        layout.Refusal.Should().Contain("program you run yourself");
    }
}
