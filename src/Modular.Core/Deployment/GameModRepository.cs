using System.Globalization;
using Microsoft.Extensions.Logging;
using Modular.Core.Database;

namespace Modular.Core.Deployment;

/// <summary>
/// The deployed mod set for each game, and the deployment method each game uses.
/// </summary>
/// <remarks>
/// This is the table the deployer reads. The install order comes from, in priority order,
/// a profile's explicit list, then the stored <c>order_index</c>, then install sequence —
/// and "later wins" is the one rule the user has to learn. Games that apply mods in an
/// order of their own also keep <c>load_index</c>, which follows the same rule.
/// </remarks>
public sealed class GameModRepository
{
    private readonly ModularDatabase _database;
    private readonly ILogger<GameModRepository>? _logger;

    /// <summary>
    /// Creates a repository.
    /// </summary>
    /// <param name="database">Modular database.</param>
    /// <param name="logger">Optional logger.</param>
    public GameModRepository(ModularDatabase database, ILogger<GameModRepository>? logger = null)
    {
        _database = database;
        _logger = logger;
    }

    /// <summary>
    /// Raised after any change to a game's mod set (installed, removed, enabled, reordered,
    /// renamed, restored), with the game's key; from whichever thread made the change. Every
    /// list of a game's mods listens to this one event, so none goes stale after a change made
    /// elsewhere in the same process.
    /// </summary>
    public static event EventHandler<string>? Changed;

    private static void RaiseChanged(string gameKey) => Changed?.Invoke(null, gameKey);

    public async Task<GameModRecord> UpsertAsync(GameModRecord record, CancellationToken ct = default)
    {
        var result = await UpsertCoreAsync(record, ct);
        RaiseChanged(record.GameKey);
        return result;
    }

    public async Task<bool> RemoveAsync(string gameKey, string modId, CancellationToken ct = default)
    {
        var result = await RemoveCoreAsync(gameKey, modId, ct);
        RaiseChanged(gameKey);
        return result;
    }

    public async Task<bool> SetEnabledAsync(string gameKey, string modId, bool enabled, CancellationToken ct = default)
    {
        var result = await SetEnabledCoreAsync(gameKey, modId, enabled, ct);
        RaiseChanged(gameKey);
        return result;
    }

    public async Task<bool> SetDisplayNameAsync(string gameKey, string modId, string displayName, CancellationToken ct = default)
    {
        var result = await SetDisplayNameCoreAsync(gameKey, modId, displayName, ct);
        RaiseChanged(gameKey);
        return result;
    }

    public async Task ReplaceAllAsync(string gameKey, IReadOnlyList<GameModRecord> records, CancellationToken ct = default)
    {
        await ReplaceAllCoreAsync(gameKey, records, ct);
        RaiseChanged(gameKey);
    }

    private async Task SetPositionsAsync(string gameKey, IReadOnlyList<string> modIdsInOrder, string column, Func<GameModRecord, int> current, CancellationToken ct)
    {
        await SetPositionsCoreAsync(gameKey, modIdsInOrder, column, current, ct);
        RaiseChanged(gameKey);
    }

    /// <summary>
    /// Records a mod as part of a game's deployment, or updates it if already present.
    /// </summary>
    /// <param name="record">The mod to record. A null order appends it.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The stored record, with its resolved order index.</returns>
    private async Task<GameModRecord> UpsertCoreAsync(
        GameModRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        var connection = await _database.GetConnectionAsync();
        var existing = await GetAsync(record.GameKey, record.ModId, ct);

        // A reinstall keeps its place in the order; a new mod goes last, which is where
        // "later wins" means "wins".
        var orderIndex = record.OrderIndex
            ?? existing?.OrderIndex
            ?? await GetNextOrderIndexAsync(record.GameKey, ct);

        // The load order works the same way, and separately: a reinstall keeps its load
        // position, and a new mod loads last.
        var loadIndex = record.LoadIndex
            ?? existing?.LoadIndex
            ?? await GetNextLoadIndexAsync(record.GameKey, ct);

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO game_mod
                (game_key, mod_id, module_id, installer_id, staging_path, order_index,
                 enabled, installed_at, source, source_file_id, changeset_id, display_name,
                 load_index, install_choices)
            VALUES
                ($gameKey, $modId, $moduleId, $installerId, $stagingPath, $orderIndex,
                 $enabled, $installedAt, $source, $sourceFileId, $changesetId, $displayName,
                 $loadIndex, $installChoices)
            ON CONFLICT(game_key, mod_id) DO UPDATE SET
                module_id      = excluded.module_id,
                installer_id   = excluded.installer_id,
                staging_path   = excluded.staging_path,
                order_index    = excluded.order_index,
                enabled        = excluded.enabled,
                installed_at   = excluded.installed_at,
                source         = excluded.source,
                source_file_id = excluded.source_file_id,
                changeset_id   = excluded.changeset_id,
                display_name   = excluded.display_name,
                load_index     = excluded.load_index,
                -- A reinstall that carries no answers keeps the saved ones.
                install_choices = COALESCE(excluded.install_choices, game_mod.install_choices);
            """;

        cmd.Parameters.AddWithValue("$gameKey", record.GameKey);
        cmd.Parameters.AddWithValue("$modId", record.ModId);
        cmd.Parameters.AddWithValue("$moduleId", (object?)record.ModuleId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$installerId", (object?)record.InstallerId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$stagingPath", record.StagingPath);
        cmd.Parameters.AddWithValue("$orderIndex", orderIndex);
        cmd.Parameters.AddWithValue("$enabled", record.Enabled ? 1 : 0);
        cmd.Parameters.AddWithValue(
            "$installedAt", record.InstalledAtUtc ?? DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$source", record.Source);
        cmd.Parameters.AddWithValue("$sourceFileId", (object?)record.SourceFileId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$changesetId", (object?)record.ChangesetId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$displayName", (object?)record.DisplayName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$installChoices", (object?)Modular.Core.Installers.InstallChoices.ToJson(record.InstallChoices) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$loadIndex", loadIndex);

        await cmd.ExecuteNonQueryAsync(ct);

        _logger?.LogDebug(
            "Recorded mod {ModId} for {GameKey} at order {Order}",
            record.ModId, record.GameKey, orderIndex);

        return record with { OrderIndex = orderIndex, LoadIndex = loadIndex };
    }

    /// <summary>
    /// Lists a game's mods in load order.
    /// </summary>
    /// <param name="gameKey">Game key.</param>
    /// <param name="enabledOnly">Whether to omit disabled mods.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The mods, ordered so the last entry wins.</returns>
    public async Task<List<GameModRecord>> ListAsync(
        string gameKey, bool enabledOnly = false, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT game_key, mod_id, module_id, installer_id, staging_path, order_index,
                   enabled, installed_at, source, source_file_id, changeset_id, display_name,
                   load_index, install_choices
            FROM game_mod
            WHERE game_key = $gameKey {(enabledOnly ? "AND enabled = 1" : string.Empty)}
            ORDER BY order_index, mod_id
            """;
        cmd.Parameters.AddWithValue("$gameKey", gameKey);

        var results = new List<GameModRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
            results.Add(Read(reader));

        return results;
    }

    /// <summary>
    /// Gets one mod.
    /// </summary>
    /// <param name="gameKey">Game key.</param>
    /// <param name="modId">Mod identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The mod, or <c>null</c> when it is not part of the deployment.</returns>
    public async Task<GameModRecord?> GetAsync(
        string gameKey, string modId, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT game_key, mod_id, module_id, installer_id, staging_path, order_index,
                   enabled, installed_at, source, source_file_id, changeset_id, display_name,
                   load_index, install_choices
            FROM game_mod WHERE game_key = $gameKey AND mod_id = $modId
            """;
        cmd.Parameters.AddWithValue("$gameKey", gameKey);
        cmd.Parameters.AddWithValue("$modId", modId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    /// <summary>
    /// Finds the mod a changeset installed.
    /// </summary>
    /// <param name="changesetId">Changeset identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The mod, or <c>null</c> when no managed mod references it.</returns>
    public async Task<GameModRecord?> GetByChangesetAsync(
        string changesetId, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT game_key, mod_id, module_id, installer_id, staging_path, order_index,
                   enabled, installed_at, source, source_file_id, changeset_id, display_name,
                   load_index, install_choices
            FROM game_mod WHERE changeset_id = $changesetId LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$changesetId", changesetId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    /// <summary>
    /// Removes a mod from a game's deployment.
    /// </summary>
    /// <param name="gameKey">Game key.</param>
    /// <param name="modId">Mod identifier.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when a row was removed.</returns>
    private async Task<bool> RemoveCoreAsync(
        string gameKey, string modId, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM game_mod WHERE game_key = $gameKey AND mod_id = $modId";
        cmd.Parameters.AddWithValue("$gameKey", gameKey);
        cmd.Parameters.AddWithValue("$modId", modId);

        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// Rewrites a game's install order.
    /// </summary>
    /// <param name="gameKey">Game key.</param>
    /// <param name="modIdsInOrder">Mod ids, first to last; the last wins.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the order is stored.</returns>
    /// <remarks>
    /// Mods not named keep their relative order after the ones that were, so a partial
    /// reorder is a valid request rather than a way to lose mods.
    /// </remarks>
    public Task SetOrderAsync(
        string gameKey, IReadOnlyList<string> modIdsInOrder, CancellationToken ct = default) =>
        SetPositionsAsync(gameKey, modIdsInOrder, "order_index", m => m.OrderIndex ?? 0, ct);

    /// <summary>
    /// Rewrites a game's load order, the one kept apart from the install order.
    /// </summary>
    /// <param name="gameKey">Game key.</param>
    /// <param name="modIdsInOrder">Mod ids, first loaded to last; the last wins.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the order is stored.</returns>
    /// <remarks>
    /// As with <see cref="SetOrderAsync"/>, mods not named keep their relative load order
    /// after the ones that were.
    /// </remarks>
    public Task SetLoadOrderAsync(
        string gameKey, IReadOnlyList<string> modIdsInOrder, CancellationToken ct = default) =>
        SetPositionsAsync(gameKey, modIdsInOrder, "load_index", m => m.LoadIndex ?? m.OrderIndex ?? 0, ct);

    // Numbers the named mods 0..n in the given order, then the rest in their current
    // order by the same column. The column is a constant from this class, never input.
    private async Task SetPositionsCoreAsync(
        string gameKey,
        IReadOnlyList<string> modIdsInOrder,
        string column,
        Func<GameModRecord, int> current,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(modIdsInOrder);

        var existing = (await ListAsync(gameKey, enabledOnly: false, ct))
            .OrderBy(current)
            .ThenBy(m => m.ModId, StringComparer.Ordinal)
            .ToList();

        var ordered = modIdsInOrder
            .Select(id => existing.FirstOrDefault(m =>
                string.Equals(m.ModId, id, StringComparison.OrdinalIgnoreCase))?.ModId)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        ordered.AddRange(existing
            .Select(m => m.ModId)
            .Where(id => !ordered.Contains(id, StringComparer.OrdinalIgnoreCase)));

        var connection = await _database.GetConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(ct);

        try
        {
            for (var i = 0; i < ordered.Count; i++)
            {
                await using var cmd = connection.CreateCommand();
                cmd.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
                cmd.CommandText = $"""
                    UPDATE game_mod SET {column} = $order
                    WHERE game_key = $gameKey AND mod_id = $modId
                    """;
                cmd.Parameters.AddWithValue("$order", i);
                cmd.Parameters.AddWithValue("$gameKey", gameKey);
                cmd.Parameters.AddWithValue("$modId", ordered[i]);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Enables or disables a mod.
    /// </summary>
    /// <param name="gameKey">Game key.</param>
    /// <param name="modId">Mod identifier.</param>
    /// <param name="enabled">Whether the mod should be deployed.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True when a row was updated.</returns>
    private async Task<bool> SetEnabledCoreAsync(
        string gameKey, string modId, bool enabled, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE game_mod SET enabled = $enabled
            WHERE game_key = $gameKey AND mod_id = $modId
            """;
        cmd.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$gameKey", gameKey);
        cmd.Parameters.AddWithValue("$modId", modId);

        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>Records the game build a game's mod set was deployed on.</summary>
    public async Task SetDeployBuildAsync(string gameKey, Depots.BuildStamp stamp, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO deploy_build (game_key, build_json, stamped_at_utc) VALUES ($key, $json, $at)
            ON CONFLICT(game_key) DO UPDATE SET build_json = excluded.build_json, stamped_at_utc = excluded.stamped_at_utc
            """;
        cmd.Parameters.AddWithValue("$key", gameKey);
        cmd.Parameters.AddWithValue("$json", stamp.ToJson());
        cmd.Parameters.AddWithValue("$at", stamp.StampedAt.ToString("o"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The game build a game's mod set was last deployed on, if recorded.</summary>
    public async Task<Depots.BuildStamp?> GetDeployBuildAsync(string gameKey, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT build_json FROM deploy_build WHERE game_key = $key";
        cmd.Parameters.AddWithValue("$key", gameKey);
        return Depots.BuildStamp.FromJson(await cmd.ExecuteScalarAsync(ct) as string);
    }

    /// <summary>Every installed mod's listed name, by the changeset that installed it.</summary>
    public async Task<Dictionary<string, string>> ListNamesByChangesetAsync(CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT changeset_id, display_name FROM game_mod WHERE changeset_id IS NOT NULL AND display_name IS NOT NULL";
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            names[reader.GetString(0)] = reader.GetString(1);
        return names;
    }

    /// <summary>Sets the name a mod is listed under.</summary>
    /// <returns>True when a row was updated.</returns>
    private async Task<bool> SetDisplayNameCoreAsync(
        string gameKey, string modId, string displayName, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE game_mod SET display_name = $name
            WHERE game_key = $gameKey AND mod_id = $modId
            """;
        cmd.Parameters.AddWithValue("$name", displayName);
        cmd.Parameters.AddWithValue("$gameKey", gameKey);
        cmd.Parameters.AddWithValue("$modId", modId);

        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// Whether a profile still needs a mod's staged files: the snapshot a profile points at
    /// lists that staging tree. Uninstalling the mod from the current loadout must then keep
    /// the tree, or switching back to that profile could not restore the mod (its archive is
    /// usually released once staged).
    /// </summary>
    public async Task<bool> IsStagingKeptByProfileAsync(string stagingPath, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT 1 FROM snapshot_game_mod g JOIN profile p ON p.snapshot_id = g.snapshot_id
            WHERE g.staging_path = $path LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$path", stagingPath);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    /// <summary>
    /// Replaces a game's entire mod set in one transaction.
    /// </summary>
    /// <param name="gameKey">Game key.</param>
    /// <param name="records">The mod set to store, in load order.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the set is stored.</returns>
    /// <remarks>
    /// Used by snapshot restore, which must reach the recorded state in one step and then
    /// deploy exactly once — not purge and redeploy per mod.
    /// </remarks>
    private async Task ReplaceAllCoreAsync(
        string gameKey, IReadOnlyList<GameModRecord> records, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(records);

        var connection = await _database.GetConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(ct);

        try
        {
            await using (var delete = connection.CreateCommand())
            {
                delete.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
                delete.CommandText = "DELETE FROM game_mod WHERE game_key = $gameKey";
                delete.Parameters.AddWithValue("$gameKey", gameKey);
                await delete.ExecuteNonQueryAsync(ct);
            }

            for (var i = 0; i < records.Count; i++)
            {
                var record = records[i];

                await using var insert = connection.CreateCommand();
                insert.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
                insert.CommandText = """
                    INSERT INTO game_mod
                        (game_key, mod_id, module_id, installer_id, staging_path, order_index,
                         enabled, installed_at, source, source_file_id, changeset_id, display_name,
                         load_index, install_choices)
                    VALUES
                        ($gameKey, $modId, $moduleId, $installerId, $stagingPath, $orderIndex,
                         $enabled, $installedAt, $source, $sourceFileId, $changesetId, $displayName,
                         $loadIndex, $installChoices)
                    """;
                insert.Parameters.AddWithValue("$gameKey", gameKey);
                insert.Parameters.AddWithValue("$modId", record.ModId);
                insert.Parameters.AddWithValue("$moduleId", (object?)record.ModuleId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$installerId", (object?)record.InstallerId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$stagingPath", record.StagingPath);
                insert.Parameters.AddWithValue("$orderIndex", record.OrderIndex ?? i);
                insert.Parameters.AddWithValue("$enabled", record.Enabled ? 1 : 0);
                insert.Parameters.AddWithValue(
                    "$installedAt",
                    record.InstalledAtUtc ?? DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                insert.Parameters.AddWithValue("$source", record.Source);
                insert.Parameters.AddWithValue("$sourceFileId", (object?)record.SourceFileId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$changesetId", (object?)record.ChangesetId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$displayName", (object?)record.DisplayName ?? DBNull.Value);
                insert.Parameters.AddWithValue("$installChoices", (object?)Modular.Core.Installers.InstallChoices.ToJson(record.InstallChoices) ?? DBNull.Value);
                insert.Parameters.AddWithValue("$loadIndex", record.LoadIndex ?? record.OrderIndex ?? i);
                await insert.ExecuteNonQueryAsync(ct);
            }

            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Lists the game keys that have any managed mods.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The game keys.</returns>
    public async Task<List<string>> ListGameKeysAsync(CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT game_key FROM game_mod ORDER BY game_key";

        var keys = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            keys.Add(reader.GetString(0));

        return keys;
    }

    /// <summary>
    /// Reads a game's stored deployment method.
    /// </summary>
    /// <param name="gameKey">Game key.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The settings, or <c>null</c> when the game has none stored.</returns>
    public async Task<DeploymentSettings?> GetDeploySettingsAsync(
        string gameKey, CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT method, fallback FROM game_deploy_settings WHERE game_key = $gameKey";
        cmd.Parameters.AddWithValue("$gameKey", gameKey);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return null;

        var method = DeploymentMethods.ParseMethod(reader.GetString(0));
        var fallback = DeploymentMethods.ParseFallback(reader.GetString(1));

        if (method == null)
            return null;

        return new DeploymentSettings(
            method.Value,
            fallback ?? DeploymentFallback.Copy,
            "per-game setting");
    }

    /// <summary>
    /// Stores a game's deployment method.
    /// </summary>
    /// <param name="gameKey">Game key.</param>
    /// <param name="method">Method to use for this game.</param>
    /// <param name="fallback">What to do when the method is unavailable for a file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the setting is stored.</returns>
    public async Task SetDeploySettingsAsync(
        string gameKey,
        DeploymentMethod method,
        DeploymentFallback fallback,
        CancellationToken ct = default)
    {
        var connection = await _database.GetConnectionAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO game_deploy_settings (game_key, method, fallback, updated_at_utc)
            VALUES ($gameKey, $method, $fallback, $now)
            ON CONFLICT(game_key) DO UPDATE SET
                method         = excluded.method,
                fallback       = excluded.fallback,
                updated_at_utc = excluded.updated_at_utc;
            """;
        cmd.Parameters.AddWithValue("$gameKey", gameKey);
        cmd.Parameters.AddWithValue("$method", method.ToName());
        cmd.Parameters.AddWithValue("$fallback", fallback.ToName());
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));

        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<int> GetNextOrderIndexAsync(string gameKey, CancellationToken ct)
    {
        var connection = await _database.GetConnectionAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT COALESCE(MAX(order_index), -1) + 1 FROM game_mod WHERE game_key = $gameKey";
        cmd.Parameters.AddWithValue("$gameKey", gameKey);

        var value = await cmd.ExecuteScalarAsync(ct);
        return value is long next ? (int)next : 0;
    }

    private async Task<int> GetNextLoadIndexAsync(string gameKey, CancellationToken ct)
    {
        var connection = await _database.GetConnectionAsync();

        await using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT COALESCE(MAX(load_index), -1) + 1 FROM game_mod WHERE game_key = $gameKey";
        cmd.Parameters.AddWithValue("$gameKey", gameKey);

        var value = await cmd.ExecuteScalarAsync(ct);
        return value is long next ? (int)next : 0;
    }

    private static GameModRecord Read(Microsoft.Data.Sqlite.SqliteDataReader reader) => new()
    {
        GameKey = reader.GetString(0),
        ModId = reader.GetString(1),
        ModuleId = reader.IsDBNull(2) ? null : reader.GetString(2),
        InstallerId = reader.IsDBNull(3) ? null : reader.GetString(3),
        StagingPath = reader.GetString(4),
        OrderIndex = reader.GetInt32(5),
        Enabled = reader.GetInt32(6) != 0,
        InstalledAtUtc = reader.IsDBNull(7) ? null : reader.GetString(7),
        Source = reader.IsDBNull(8) ? "local" : reader.GetString(8),
        SourceFileId = reader.IsDBNull(9) ? null : reader.GetString(9),
        ChangesetId = reader.IsDBNull(10) ? null : reader.GetString(10),
        DisplayName = reader.IsDBNull(11) ? null : reader.GetString(11),
        LoadIndex = reader.IsDBNull(12) ? reader.GetInt32(5) : reader.GetInt32(12),
        InstallChoices = reader.FieldCount > 13 && !reader.IsDBNull(13)
            ? Modular.Core.Installers.InstallChoices.FromJson(reader.GetString(13)) : null
    };
}

/// <summary>
/// One mod in a game's deployment.
/// </summary>
public sealed record GameModRecord
{
    /// <summary>Key of the game this mod is deployed to.</summary>
    public required string GameKey { get; init; }

    /// <summary>Mod identifier, unique within the game.</summary>
    public required string ModId { get; init; }

    /// <summary>Module that owns the game.</summary>
    public string? ModuleId { get; init; }

    /// <summary>Installer that staged the mod.</summary>
    public string? InstallerId { get; init; }

    /// <summary>Absolute path of the mod's staging tree.</summary>
    public required string StagingPath { get; init; }

    /// <summary>
    /// Position in the install order, later winning: which mod's file is deployed when two
    /// mods ship the same one. Null on insert means "append".
    /// </summary>
    public int? OrderIndex { get; init; }

    /// <summary>
    /// Position in the game's load order, later winning, for games that keep one apart
    /// from the install order. Null on insert means "load last".
    /// </summary>
    public int? LoadIndex { get; init; }

    /// <summary>Whether the mod is deployed.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>When the mod was installed, ISO 8601 UTC.</summary>
    public string? InstalledAtUtc { get; init; }

    /// <summary>Where the mod came from: <c>nexus</c>, <c>gamebanana</c> or <c>local</c>.</summary>
    public string Source { get; init; } = "local";

    /// <summary>
    /// Backend file id, kept so a 1-Click or update flow can find the same file later.
    /// </summary>
    public string? SourceFileId { get; init; }

    /// <summary>Changeset that installed this mod.</summary>
    public string? ChangesetId { get; init; }

    /// <summary>Human-readable name, for order listings.</summary>
    public string? DisplayName { get; init; }

    /// <summary>The installer answers the mod was installed with (question id → option id).</summary>
    public IReadOnlyDictionary<string, string>? InstallChoices { get; init; }
}
