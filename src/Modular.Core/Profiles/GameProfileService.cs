using Microsoft.Data.Sqlite;
using Modular.Core.Database;
using Modular.Core.Depots;
using Modular.Core.Installers;
using Modular.Core.Snapshots;
using Modular.Sdk.Installers;

namespace Modular.Core.Profiles;

/// <summary>A game Modular manages mods for, as profiles need it.</summary>
/// <param name="GameKey">Modular's key for the game (a Steam app id, or a module id such as <c>enshrouded</c>).</param>
/// <param name="AppId">The Steam app id, or 0 for a game outside Steam.</param>
/// <param name="Name">Its name, for snapshot records.</param>
/// <param name="InstallPath">Its install folder.</param>
public sealed record ProfileGame(string GameKey, int AppId, string Name, string InstallPath);

/// <summary>
/// A named loadout of one game: which mods, which are on, their order and installer answers,
/// and the game build they were set up on. It points at its latest snapshot.
/// </summary>
public sealed record GameProfile(
    string ProfileId, string GameKey, string Name, string? Description, string? SnapshotId,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>What switching profiles did.</summary>
public sealed class ProfileSwitchResult
{
    public bool Success => Errors.Count == 0;

    public GameProfile? Left { get; init; }

    public required GameProfile Entered { get; init; }

    /// <summary>The snapshot the profile left was saved to.</summary>
    public string? SavedSnapshotId { get; init; }

    public SnapshotRestoreResult? Restore { get; init; }

    /// <summary>
    /// The build the profile was set up on, when the game is on another. Switching the game's
    /// version to it is a separate step (it downloads, and needs Steam closed).
    /// </summary>
    public BuildStamp? ProfileBuild { get; init; }

    public BuildStamp? CurrentBuild { get; init; }

    public bool BuildDiffers => ProfileBuild is not null && CurrentBuild is not null && !ProfileBuild.SameBuildAs(CurrentBuild);

    public List<string> Errors { get; } = new();
}

/// <summary>
/// Profiles: named loadouts over the snapshot history. A profile points at a snapshot; any
/// snapshot can start a profile or become one's state. Switching saves the current state into
/// the profile being left (a new snapshot it then points at) and restores the other profile's
/// snapshot, so each profile comes back exactly as it was left.
/// </summary>
/// <remarks>
/// Mods are stored once and shared: profiles differ in which mods are deployed, whether they're
/// on, their order and installer answers. A staged mod a profile still uses is kept when it is
/// uninstalled from the current loadout (<see cref="Deployment.GameModRepository.IsStagingKeptByProfileAsync"/>).
/// Updating a mod updates it for every profile that has it.
/// </remarks>
public sealed class GameProfileService
{
    private readonly ModularDatabase _database;
    private readonly SnapshotManager _snapshots;
    private readonly ModInstallationService _install;
    private readonly Func<int, BuildStamp?> _currentBuild;

    public GameProfileService(ModularDatabase database, SnapshotManager snapshots, ModInstallationService install,
        Func<int, BuildStamp?>? currentBuild = null)
    {
        _database = database;
        _snapshots = snapshots;
        _install = install;
        _currentBuild = currentBuild ?? (appId => appId > 0 ? BuildStamp.ForApp((uint)appId) : null);
    }

    /// <summary>A game's profiles, by name.</summary>
    public async Task<IReadOnlyList<GameProfile>> ListAsync(string gameKey, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM profile WHERE game_key = $game ORDER BY name COLLATE NOCASE";
        cmd.Parameters.AddWithValue("$game", gameKey);
        var list = new List<GameProfile>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(Read(reader));
        return list;
    }

    public async Task<GameProfile?> GetAsync(string profileId, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM profile WHERE profile_id = $id";
        cmd.Parameters.AddWithValue("$id", profileId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    /// <summary>A profile by name (any case) or id.</summary>
    public async Task<GameProfile?> FindAsync(string gameKey, string nameOrId, CancellationToken ct = default) =>
        (await ListAsync(gameKey, ct)).FirstOrDefault(p =>
            string.Equals(p.Name, nameOrId, StringComparison.OrdinalIgnoreCase) || p.ProfileId == nameOrId);

    /// <summary>The profile the game is on, if any.</summary>
    public async Task<GameProfile?> GetActiveAsync(string gameKey, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM profile WHERE profile_id = (SELECT profile_id FROM active_profile WHERE game_key = $game)";
        cmd.Parameters.AddWithValue("$game", gameKey);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    /// <summary>
    /// Makes a profile of the game's current loadout and puts the game on it. While on it,
    /// changes belong to it: they are saved into it when switching away.
    /// </summary>
    public async Task<GameProfile> CreateFromCurrentAsync(ProfileGame game, string name, string? description = null, CancellationToken ct = default)
    {
        var snapshot = await SnapshotAsync(game, $"Profile {name}", ct);
        var profile = await InsertAsync(game.GameKey, name, description, snapshot.SnapshotId, ct);
        await SetActiveAsync(game.GameKey, profile.ProfileId, ct);
        return profile;
    }

    /// <summary>Makes a profile whose state is an existing snapshot (the game stays as it is).</summary>
    public async Task<GameProfile> CreateFromSnapshotAsync(string gameKey, string snapshotId, string name, string? description = null, CancellationToken ct = default)
    {
        _ = await _snapshots.GetSnapshotAsync(snapshotId, ct) ?? throw new InvalidOperationException($"There is no snapshot {snapshotId}.");
        return await InsertAsync(gameKey, name, description, snapshotId, ct);
    }

    /// <summary>
    /// Makes a snapshot a profile's state. On the game's active profile, that changes nothing on
    /// disk until the profile is switched to again; switch to it to apply it now.
    /// </summary>
    public async Task<GameProfile> AttachSnapshotAsync(string profileId, string snapshotId, CancellationToken ct = default)
    {
        _ = await _snapshots.GetSnapshotAsync(snapshotId, ct) ?? throw new InvalidOperationException($"There is no snapshot {snapshotId}.");
        await UpdateHeadAsync(profileId, snapshotId, ct);
        return await GetAsync(profileId, ct) ?? throw new InvalidOperationException($"There is no profile {profileId}.");
    }

    /// <summary>Saves the game's current loadout into its active profile now (switching does it too).</summary>
    public async Task<GameProfile?> SaveActiveAsync(ProfileGame game, CancellationToken ct = default)
    {
        var active = await GetActiveAsync(game.GameKey, ct);
        if (active is null)
            return null;
        var snapshot = await SnapshotAsync(game, $"Profile {active.Name}", ct);
        await UpdateHeadAsync(active.ProfileId, snapshot.SnapshotId, ct);
        return await GetAsync(active.ProfileId, ct);
    }

    public async Task<GameProfile> RenameAsync(string profileId, string name, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE profile SET name = $name, updated_at_utc = $now WHERE profile_id = $id";
        cmd.Parameters.AddWithValue("$name", ValidName(name));
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$id", profileId);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new InvalidOperationException($"This game already has a profile named \"{name}\".");
        }
        return await GetAsync(profileId, ct) ?? throw new InvalidOperationException($"There is no profile {profileId}.");
    }

    /// <summary>Deletes a profile. Its snapshots stay in the history; the game's mods are not touched.</summary>
    public async Task DeleteAsync(string profileId, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();
        foreach (var sql in new[] { "DELETE FROM active_profile WHERE profile_id = $id", "DELETE FROM profile WHERE profile_id = $id" })
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$id", profileId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>
    /// Puts the game on another profile: saves the current loadout into the profile being left
    /// (or, with none active, into a snapshot so nothing is lost), restores the target's
    /// snapshot and deploys it. Reports when the target was set up on another game build.
    /// </summary>
    public async Task<ProfileSwitchResult> SwitchAsync(
        ProfileGame game, string profileId, IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
    {
        var target = await GetAsync(profileId, ct) ?? throw new InvalidOperationException($"There is no profile {profileId}.");
        if (target.GameKey != game.GameKey)
            throw new InvalidOperationException($"Profile \"{target.Name}\" is for another game.");
        if (target.SnapshotId is null)
            throw new InvalidOperationException($"Profile \"{target.Name}\" has no saved state yet.");

        var left = await GetActiveAsync(game.GameKey, ct);
        var currentBuild = _currentBuild(game.AppId);

        if (left?.ProfileId == target.ProfileId)
        {
            return new ProfileSwitchResult
            {
                Left = left, Entered = target, CurrentBuild = currentBuild,
                ProfileBuild = (await _snapshots.GetSnapshotAsync(target.SnapshotId, ct))?.Build
            };
        }

        // Save first: if anything below fails, the state being left is already safe.
        progress?.Report(new InstallProgress { CurrentOperation = left is null ? "Saving the current mods..." : $"Saving profile {left.Name}..." });
        var saved = await SnapshotAsync(game, left is null ? $"Before switching to {target.Name}" : $"Profile {left.Name}", ct);
        if (left is not null)
            await UpdateHeadAsync(left.ProfileId, saved.SnapshotId, ct);

        progress?.Report(new InstallProgress { CurrentOperation = $"Restoring profile {target.Name}..." });
        var restore = await _snapshots.RestoreSnapshotAsync(target.SnapshotId, _install, progress, ct);
        var targetSnapshot = await _snapshots.GetSnapshotAsync(target.SnapshotId, ct);

        var result = new ProfileSwitchResult
        {
            Left = left, Entered = target, SavedSnapshotId = saved.SnapshotId, Restore = restore,
            ProfileBuild = targetSnapshot?.Build, CurrentBuild = currentBuild
        };
        if (restore.Error is { } error)
            result.Errors.Add(error);
        result.Errors.AddRange(restore.Errors);

        // On the target even when part of it couldn't come back, so its next save keeps what did.
        await SetActiveAsync(game.GameKey, target.ProfileId, ct);
        return result;
    }

    private Task<SnapshotRecord> SnapshotAsync(ProfileGame game, string name, CancellationToken ct) =>
        _snapshots.CreateSnapshotAsync(game.AppId, game.Name, game.InstallPath, SnapshotTrigger.Profile, name: name, ct: ct, gameKey: game.GameKey);

    private async Task<GameProfile> InsertAsync(string gameKey, string name, string? description, string snapshotId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var profile = new GameProfile(Guid.NewGuid().ToString("N")[..12], gameKey, ValidName(name), description, snapshotId, now, now);
        var connection = await _database.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO profile (profile_id, game_key, name, description, snapshot_id, created_at_utc, updated_at_utc)
            VALUES ($id, $game, $name, $desc, $snap, $now, $now)
            """;
        cmd.Parameters.AddWithValue("$id", profile.ProfileId);
        cmd.Parameters.AddWithValue("$game", gameKey);
        cmd.Parameters.AddWithValue("$name", profile.Name);
        cmd.Parameters.AddWithValue("$desc", (object?)description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$snap", snapshotId);
        cmd.Parameters.AddWithValue("$now", now.ToString("o"));
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new InvalidOperationException($"This game already has a profile named \"{profile.Name}\".");
        }
        return profile;
    }

    private async Task UpdateHeadAsync(string profileId, string snapshotId, CancellationToken ct)
    {
        var connection = await _database.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "UPDATE profile SET snapshot_id = $snap, updated_at_utc = $now WHERE profile_id = $id";
        cmd.Parameters.AddWithValue("$snap", snapshotId);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$id", profileId);
        if (await cmd.ExecuteNonQueryAsync(ct) == 0)
            throw new InvalidOperationException($"There is no profile {profileId}.");
    }

    private async Task SetActiveAsync(string gameKey, string profileId, CancellationToken ct)
    {
        var connection = await _database.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO active_profile (game_key, profile_id) VALUES ($game, $id) ON CONFLICT(game_key) DO UPDATE SET profile_id = $id";
        cmd.Parameters.AddWithValue("$game", gameKey);
        cmd.Parameters.AddWithValue("$id", profileId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string ValidName(string name)
    {
        var trimmed = name.Trim();
        return trimmed.Length == 0 ? throw new InvalidOperationException("A profile needs a name.") : trimmed;
    }

    private const string Columns = "profile_id, game_key, name, description, snapshot_id, created_at_utc, updated_at_utc";

    private static GameProfile Read(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
        DateTimeOffset.Parse(r.GetString(5), System.Globalization.CultureInfo.InvariantCulture),
        DateTimeOffset.Parse(r.GetString(6), System.Globalization.CultureInfo.InvariantCulture));
}
