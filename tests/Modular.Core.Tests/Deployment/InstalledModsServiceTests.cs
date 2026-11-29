using System.IO.Compression;
using FluentAssertions;
using Modular.Core.Database;
using Modular.Core.Deployment;
using Modular.Core.Installers;
using Xunit;

namespace Modular.Core.Tests.Deployment;

/// <summary>The one place front ends list, toggle and remove a game's mods.</summary>
public sealed class InstalledModsServiceTests : IAsyncLifetime
{
    private readonly List<string> _dirs = new();
    private ModularDatabase _database = null!;
    private ModInstallationService _install = null!;
    private InstalledModsService _mods = null!;
    private string _game = null!;

    public async Task InitializeAsync()
    {
        _database = new ModularDatabase(Path.Combine(NewDir("db"), "modular.db"));
        await _database.InitializeAsync();
        _install = new ModInstallationService(_database, stagingBasePath: Path.Combine(NewDir("config"), "staging"));
        _mods = new InstalledModsService(_install);
        _game = NewDir("game");
    }

    private async Task<string> InstallAsync(string? modId, string file, string? archiveName = null)
    {
        var archive = Path.Combine(NewDir("zip"), (archiveName ?? modId) + ".zip");
        using (var zip = new ZipArchive(File.Create(archive), ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry(file).Open()))
            writer.Write(file);
        var result = await _install.InstallAsync(archive, _game, new ModInstallationOptions { ModId = modId, AllowOverwrite = true, AutoSnapshot = false });
        result.Success.Should().BeTrue(result.Error);
        return result.GameKey!;
    }

    [Fact]
    public async Task Toggle_ChangesOnlyWhatDiffers_AndRedeploys()
    {
        var key = await InstallAsync("mod-a", "data/a.txt");
        await InstallAsync("mod-b", "data/b.txt");

        var off = await _mods.SetEnabledAsync(_game, ["mod-a"], enabled: false);
        off.Success.Should().BeTrue(off.Error);
        off.Changed.Should().Be(1);
        File.Exists(Path.Combine(_game, "data/a.txt")).Should().BeFalse();

        var again = await _mods.SetEnabledAsync(_game, ["mod-a", "mod-b"], enabled: false);
        again.AlreadySet.Should().HaveCount(1);
        again.Changed.Should().Be(1);

        (await _mods.ListAsync(key)).Select(m => (m.ModId, m.Enabled)).Should().BeEquivalentTo(new[] { ("mod-a", false), ("mod-b", false) });
    }

    [Fact]
    public async Task UnknownMods_ChangeNothing()
    {
        await InstallAsync("mod-a", "data/a.txt");

        var result = await _mods.SetEnabledAsync(_game, ["mod-a", "nope"], enabled: false);

        result.Success.Should().BeFalse();
        result.Unknown.Should().Equal("nope");
        File.Exists(Path.Combine(_game, "data/a.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task Remove_TakesTheModOut()
    {
        var key = await InstallAsync("mod-a", "data/a.txt");

        (await _mods.RemoveAsync(_game, "mod-a")).Success.Should().BeTrue();

        (await _mods.ListAsync(key)).Should().BeEmpty();
        File.Exists(Path.Combine(_game, "data/a.txt")).Should().BeFalse();
    }

    private string NewDir(string label)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"modular-{label}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        foreach (var dir in _dirs.Where(Directory.Exists))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // Test cleanup only.
            }
        }
    }

    [Fact]
    public async Task AModNamedAfterItsNexusFile_IsListedByItsName()
    {
        var key = await InstallAsync(null, "archive/pc/mod/c.archive", "Chrysalis 29272 1.9.2 2026-11-28T09-14Z vD6JDHMD8");

        (await _mods.ListAsync(key)).Single().Name.Should().Be("Chrysalis");
    }

    [Fact]
    public async Task EveryChangeToAModSet_IsAnnounced()
    {
        var changed = new List<string>();
        void OnChanged(object? _, string key) { lock (changed) changed.Add(key); }
        GameModRepository.Changed += OnChanged;
        try
        {
            var key = await InstallAsync("mod-a", "data/a.txt");
            await _mods.SetEnabledAsync(_game, ["mod-a"], enabled: false);
            await _mods.RemoveAsync(_game, "mod-a");

            lock (changed)
                changed.Count(k => k == key).Should().BeGreaterThanOrEqualTo(3);
        }
        finally
        {
            GameModRepository.Changed -= OnChanged;
        }
    }
}
