using System.IO.Compression;
using FluentAssertions;
using Modular.Core.Database;
using Modular.Core.Deployment;
using Modular.Core.Installers;
using Modular.Core.Profiles;
using Modular.Core.Snapshots;
using Xunit;

namespace Modular.Core.Tests.Profiles;

/// <summary>Profiles end to end: real installs, deploys and restores into a temporary game folder.</summary>
public sealed class GameProfileServiceTests : IAsyncLifetime
{
    private readonly List<string> _tempDirs = new();
    private ModularDatabase _database = null!;
    private ModInstallationService _service = null!;
    private SnapshotManager _snapshots = null!;
    private GameProfileService _profiles = null!;
    private string _game = null!;

    public async Task InitializeAsync()
    {
        _database = new ModularDatabase(Path.Combine(NewDir("db"), "modular.db"));
        await _database.InitializeAsync();
        _snapshots = new SnapshotManager(_database, new ChangesetManager(_database));
        _service = new ModInstallationService(_database, snapshotManager: _snapshots, stagingBasePath: Path.Combine(NewDir("config"), "staging"));
        _profiles = new GameProfileService(_database, _snapshots, _service, currentBuild: _ => null);
        _game = NewDir("game");
    }

    private ProfileGame Game(string gameKey) => new(gameKey, 424242, "Test Game", _game);

    private bool Deployed(string path) => File.Exists(Path.Combine(_game, path));

    [Fact]
    public async Task SwitchingSavesTheProfileLeft_AndRestoresTheOneEntered()
    {
        var a = await InstallAsync("mod-a", ("data/a.txt", "a"));
        var game = Game(a.GameKey!);
        var solo = await _profiles.CreateFromCurrentAsync(game, "Solo");

        // Family starts from Solo, then changes: mod-a off, mod-b in.
        var family = await _profiles.CreateFromSnapshotAsync(game.GameKey, solo.SnapshotId!, "Family");
        (await _profiles.SwitchAsync(game, family.ProfileId)).Success.Should().BeTrue();
        await InstallAsync("mod-b", ("data/b.txt", "b"));
        await _service.Deployment.Mods.SetEnabledAsync(game.GameKey, "mod-a", enabled: false);
        await _service.DeployGameAsync(_game);
        Deployed("data/a.txt").Should().BeFalse();

        // Back to Solo: only mod-a, on.
        var toSolo = await _profiles.SwitchAsync(game, solo.ProfileId);
        toSolo.Success.Should().BeTrue(string.Join("; ", toSolo.Errors));
        Deployed("data/a.txt").Should().BeTrue();
        Deployed("data/b.txt").Should().BeFalse();
        (await _profiles.GetActiveAsync(game.GameKey))!.Name.Should().Be("Solo");

        // And Family comes back exactly as it was left.
        (await _profiles.SwitchAsync(game, family.ProfileId)).Success.Should().BeTrue();
        Deployed("data/a.txt").Should().BeFalse();
        Deployed("data/b.txt").Should().BeTrue();
        (await _service.Deployment.Mods.ListAsync(game.GameKey)).Select(m => (m.ModId, m.Enabled))
            .Should().BeEquivalentTo(new[] { ("mod-a", false), ("mod-b", true) });
    }

    [Fact]
    public async Task EmptyProfile_MeansNoMods()
    {
        var a = await InstallAsync("mod-a", ("data/a.txt", "a"));
        var game = Game(a.GameKey!);
        var modded = await _profiles.CreateFromCurrentAsync(game, "Modded");
        await _service.UninstallModAsync(_game, "mod-a");
        var vanilla = await _profiles.CreateFromCurrentAsync(game, "Vanilla");

        (await _profiles.SwitchAsync(game, modded.ProfileId)).Success.Should().BeTrue();
        Deployed("data/a.txt").Should().BeTrue();

        (await _profiles.SwitchAsync(game, vanilla.ProfileId)).Success.Should().BeTrue();
        Deployed("data/a.txt").Should().BeFalse();
        (await _service.Deployment.Mods.ListAsync(game.GameKey)).Should().BeEmpty();
    }

    [Fact]
    public async Task UninstallingAModAnotherProfileUses_KeepsItsStagedFiles()
    {
        var a = await InstallAsync("mod-a", ("data/a.txt", "a"));
        var game = Game(a.GameKey!);
        var solo = await _profiles.CreateFromCurrentAsync(game, "Solo");
        var record = (await _service.Deployment.Mods.ListAsync(game.GameKey)).Single();

        var family = await _profiles.CreateFromSnapshotAsync(game.GameKey, solo.SnapshotId!, "Family");
        await _profiles.SwitchAsync(game, family.ProfileId);
        (await _service.UninstallModAsync(_game, "mod-a")).Success.Should().BeTrue();

        Directory.Exists(record.StagingPath).Should().BeTrue("Solo still has mod-a");
        (await _profiles.SwitchAsync(game, solo.ProfileId)).Success.Should().BeTrue();
        Deployed("data/a.txt").Should().BeTrue();
    }

    [Fact]
    public async Task AProfilesSnapshot_CantBeDeleted()
    {
        var a = await InstallAsync("mod-a", ("data/a.txt", "a"));
        var solo = await _profiles.CreateFromCurrentAsync(Game(a.GameKey!), "Solo");

        var act = () => _snapshots.DeleteSnapshotAsync(solo.SnapshotId!);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Solo*");
    }

    [Fact]
    public async Task ProfileNames_AreUniquePerGame()
    {
        var a = await InstallAsync("mod-a", ("data/a.txt", "a"));
        await _profiles.CreateFromCurrentAsync(Game(a.GameKey!), "Solo");

        var act = () => _profiles.CreateFromCurrentAsync(Game(a.GameKey!), "solo ");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already has a profile*");
    }

    private async Task<ModInstallationResult> InstallAsync(string modId, params (string Path, string Content)[] files)
    {
        var archive = Path.Combine(NewDir("zip"), modId + ".zip");
        using (var zip = new ZipArchive(File.Create(archive), ZipArchiveMode.Create))
        {
            foreach (var (entryPath, content) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(entryPath).Open());
                writer.Write(content);
            }
        }
        var result = await _service.InstallAsync(archive, _game, new ModInstallationOptions { ModId = modId, AllowOverwrite = true, AutoSnapshot = false });
        result.Success.Should().BeTrue(result.Error);
        return result;
    }

    private string NewDir(string label)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"modular-{label}-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        foreach (var dir in _tempDirs.Where(Directory.Exists))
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
}
