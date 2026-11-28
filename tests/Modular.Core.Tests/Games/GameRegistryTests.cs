using FluentAssertions;
using Modular.Core.Database;
using Modular.Core.GameDetection;
using Modular.Core.Games;
using Xunit;

namespace Modular.Core.Tests.Games;

public sealed class GameReconcilerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly HashSet<GameSource> Steam = [GameSource.Steam];

    private static ObservedGame Seen(string appId, string name = "Game", string path = "/lib/common/Game", string? build = "100", bool full = true) =>
        new($"steam:{appId}", GameSource.Steam, appId, name, path, "/lib", appId, 1, build, full, null);

    private static RegisteredGame Known(ObservedGame g, bool present = true) => RegisteredGame.From(g, T0, T0, T0) with { Present = present };

    [Fact]
    public void NewGame_IsAdded()
    {
        var (state, changes) = GameReconciler.Reconcile([], [Seen("1")], Steam, T0);
        changes.Should().ContainSingle().Which.Kind.Should().Be(GameChangeKind.Added);
        state.Should().ContainSingle().Which.Present.Should().BeTrue();
    }

    [Fact]
    public void BuildChange_IsAnUpdate_WithTheOldBuild()
    {
        var (_, changes) = GameReconciler.Reconcile([Known(Seen("1", build: "100"))], [Seen("1", build: "200")], Steam, T0.AddDays(1));
        changes.Should().ContainSingle().Which.Should().Match<GameChange>(c => c.Kind == GameChangeKind.Updated && c.Before == "100");
    }

    [Fact]
    public void MovedRenamedAndFinished_AreEachReported()
    {
        var known = Known(Seen("1", name: "Old", path: "/a/Game", full: false));
        var (_, changes) = GameReconciler.Reconcile([known], [Seen("1", name: "New", path: "/b/Game", full: true)], Steam, T0);
        changes.Select(c => c.Kind).Should().BeEquivalentTo([GameChangeKind.Moved, GameChangeKind.Renamed, GameChangeKind.InstallFinished]);
    }

    [Fact]
    public void Missing_IsRemoved_ButKept_AndCanReturn()
    {
        var (state, changes) = GameReconciler.Reconcile([Known(Seen("1"))], [], Steam, T0);
        changes.Should().ContainSingle().Which.Kind.Should().Be(GameChangeKind.Removed);
        state.Should().ContainSingle().Which.Present.Should().BeFalse();

        var (_, back) = GameReconciler.Reconcile(state, [Seen("1")], Steam, T0);
        back.Should().ContainSingle().Which.Kind.Should().Be(GameChangeKind.Returned);
    }

    [Fact]
    public void ASourceThatWasntRead_LeavesItsGamesAlone()
    {
        var shortcut = Known(new ObservedGame("shortcut:9", GameSource.SteamShortcut, "9", "Thing", "/games/thing", null, null, 0, null, true, null));
        var (state, changes) = GameReconciler.Reconcile([shortcut], [], Steam, T0);
        changes.Should().BeEmpty();
        state.Should().ContainSingle().Which.Present.Should().BeTrue();
    }

    [Fact]
    public void NothingChanged_NothingReported() =>
        GameReconciler.Reconcile([Known(Seen("1"))], [Seen("1")], Steam, T0).Changes.Should().BeEmpty();
}

public sealed class GameLibraryServiceTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("library-").FullName;
    private ModularDatabase _database = null!;
    private string _steamApps = null!;

    private sealed class FixedLocator(string root) : ISteamLocator
    {
        public string? FindSteamRoot() => root;
    }

    public async Task InitializeAsync()
    {
        _database = new ModularDatabase(Path.Combine(_root, "modular.db"));
        await _database.InitializeAsync();
        _steamApps = Path.Combine(_root, "steam", "steamapps");
        Directory.CreateDirectory(Path.Combine(_steamApps, "common"));
    }

    public async Task DisposeAsync()
    {
        await _database.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private void WriteManifest(int appId, string name, string build) =>
        File.WriteAllText(Path.Combine(_steamApps, $"appmanifest_{appId}.acf"), $$"""
            "AppState"
            {
                "appid"		"{{appId}}"
                "name"		"{{name}}"
                "StateFlags"		"4"
                "installdir"		"{{name}}"
                "SizeOnDisk"		"1000"
                "buildid"		"{{build}}"
            }
            """);

    [Fact]
    public async Task Refresh_FindsInstalls_ThenUpdatesAndRemovals()
    {
        using var library = new GameLibraryService(_database, locator: new FixedLocator(Path.Combine(_root, "steam")));
        WriteManifest(10, "Alpha", "1");
        WriteManifest(20, "Beta", "1");

        (await library.RefreshAsync()).Select(c => c.Kind).Should().Equal(GameChangeKind.Added, GameChangeKind.Added);
        (await library.ListAsync()).Select(g => g.DisplayName).Should().Equal("Alpha", "Beta");

        WriteManifest(10, "Alpha", "2");
        File.Delete(Path.Combine(_steamApps, "appmanifest_20.acf"));
        var changes = await library.RefreshAsync();

        changes.Select(c => (c.Kind, c.Game.DisplayName)).Should().BeEquivalentTo(new[]
        {
            (GameChangeKind.Updated, "Alpha"), (GameChangeKind.Removed, "Beta"),
        });
        (await library.ListAsync()).Select(g => g.DisplayName).Should().Equal("Alpha");
    }

    [Fact]
    public async Task Watching_RefreshesWhenSteamWritesAManifest()
    {
        using var library = new GameLibraryService(_database, locator: new FixedLocator(Path.Combine(_root, "steam")),
            debounce: TimeSpan.FromMilliseconds(100));
        await library.RefreshAsync();
        var changed = new TaskCompletionSource<IReadOnlyList<GameChange>>();
        library.Changed += (_, c) => changed.TrySetResult(c);
        library.StartWatching();

        WriteManifest(30, "Gamma", "7");

        var result = await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        result.Should().ContainSingle().Which.Game.DisplayName.Should().Be("Gamma");
    }
}
