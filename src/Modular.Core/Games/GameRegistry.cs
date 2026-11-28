using Microsoft.Data.Sqlite;
using Modular.Core.Database;

namespace Modular.Core.Games;

/// <summary>Where an installation comes from. Modular manages every source the same way.</summary>
public enum GameSource
{
    /// <summary>A game Steam installed (an <c>appmanifest_*.acf</c>).</summary>
    Steam,

    /// <summary>A non-Steam game added to Steam (<c>shortcuts.vdf</c>).</summary>
    SteamShortcut,

    /// <summary>A folder the user pointed Modular at.</summary>
    Manual,

    Gog,
    Epic,
    Itch,
    Emulator,
}

/// <summary>What a source reports about one installation right now.</summary>
/// <param name="InstallId">Stable id: <c>steam:&lt;appid&gt;</c>, <c>shortcut:&lt;id&gt;</c>, <c>manual:&lt;path&gt;</c>...</param>
/// <param name="SourceId">The source's own id (Steam app id, shortcut id).</param>
/// <param name="GameKey">The key Modular keeps the game's mods under, when known.</param>
public sealed record ObservedGame(
    string InstallId, GameSource Source, string SourceId, string DisplayName, string InstallPath,
    string? LibraryRoot, string? GameKey, long SizeBytes, string? BuildId, bool FullyInstalled, string? ProtonPrefix);

/// <summary>An installation Modular knows, from any source.</summary>
public sealed record RegisteredGame(
    string InstallId, GameSource Source, string SourceId, string DisplayName, string InstallPath,
    string? LibraryRoot, string? GameKey, long SizeBytes, string? BuildId, bool FullyInstalled, string? ProtonPrefix,
    bool Present, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, DateTimeOffset LastChanged)
{
    public static RegisteredGame From(ObservedGame g, DateTimeOffset firstSeen, DateTimeOffset now, DateTimeOffset lastChanged) => new(
        g.InstallId, g.Source, g.SourceId, g.DisplayName, g.InstallPath, g.LibraryRoot, g.GameKey, g.SizeBytes, g.BuildId,
        g.FullyInstalled, g.ProtonPrefix, true, firstSeen, now, lastChanged);
}

public enum GameChangeKind
{
    /// <summary>Installed (or seen for the first time).</summary>
    Added,

    /// <summary>Uninstalled, or its source no longer lists it. Its record and mods are kept.</summary>
    Removed,

    /// <summary>Seen again after being removed.</summary>
    Returned,

    /// <summary>Moved to another folder or library.</summary>
    Moved,

    Renamed,

    /// <summary>Its build changed: the store updated (or rolled back) the game.</summary>
    Updated,

    /// <summary>A download or update finished.</summary>
    InstallFinished,
}

/// <summary>One difference between what Modular knew and what a source reports.</summary>
/// <param name="Before">The old value for <see cref="GameChangeKind.Moved"/>, <see cref="GameChangeKind.Renamed"/> and <see cref="GameChangeKind.Updated"/>.</param>
public sealed record GameChange(GameChangeKind Kind, RegisteredGame Game, string? Before = null)
{
    public override string ToString() => Kind switch
    {
        GameChangeKind.Added => $"{Game.DisplayName} was installed",
        GameChangeKind.Removed => $"{Game.DisplayName} was removed",
        GameChangeKind.Returned => $"{Game.DisplayName} is back",
        GameChangeKind.Moved => $"{Game.DisplayName} moved to {Game.InstallPath}",
        GameChangeKind.Renamed => $"{Before} is now called {Game.DisplayName}",
        GameChangeKind.Updated => $"{Game.DisplayName} was updated (build {Before} → {Game.BuildId})",
        GameChangeKind.InstallFinished => $"{Game.DisplayName} finished installing",
        _ => Kind.ToString(),
    };
}

/// <summary>
/// Compares what sources report with what Modular knows. Pure, so it is tested on its own;
/// <see cref="GameRegistry.ApplyAsync"/> stores the result.
/// </summary>
public static class GameReconciler
{
    /// <param name="known">Every installation in the registry.</param>
    /// <param name="observed">What the sources report now.</param>
    /// <param name="scanned">The sources that were read. An installation from a source that couldn't be read is left as it is.</param>
    public static (IReadOnlyList<RegisteredGame> State, IReadOnlyList<GameChange> Changes) Reconcile(
        IReadOnlyList<RegisteredGame> known, IReadOnlyList<ObservedGame> observed, IReadOnlySet<GameSource> scanned, DateTimeOffset now)
    {
        var byId = known.ToDictionary(k => k.InstallId, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var state = new List<RegisteredGame>();
        var changes = new List<GameChange>();

        foreach (var g in observed)
        {
            if (!seen.Add(g.InstallId))
                continue;
            if (!byId.TryGetValue(g.InstallId, out var old))
            {
                var added = RegisteredGame.From(g, now, now, now);
                state.Add(added);
                changes.Add(new GameChange(GameChangeKind.Added, added));
                continue;
            }

            var found = new List<GameChange>();
            var current = RegisteredGame.From(g, old.FirstSeen, now, old.LastChanged) with { GameKey = g.GameKey ?? old.GameKey };
            if (!old.Present)
                found.Add(new GameChange(GameChangeKind.Returned, current));
            else
            {
                if (!SamePath(old.InstallPath, g.InstallPath))
                    found.Add(new GameChange(GameChangeKind.Moved, current, old.InstallPath));
                if (old.DisplayName != g.DisplayName)
                    found.Add(new GameChange(GameChangeKind.Renamed, current, old.DisplayName));
                if (old.BuildId is not null && g.BuildId is not null && old.BuildId != g.BuildId)
                    found.Add(new GameChange(GameChangeKind.Updated, current, old.BuildId));
                if (!old.FullyInstalled && g.FullyInstalled)
                    found.Add(new GameChange(GameChangeKind.InstallFinished, current));
            }
            if (found.Count > 0 || old.BuildId != g.BuildId || old.SizeBytes != g.SizeBytes || old.FullyInstalled != g.FullyInstalled)
                current = current with { LastChanged = now };
            state.Add(current);
            changes.AddRange(found);
        }

        foreach (var old in known.Where(k => !seen.Contains(k.InstallId)))
        {
            if (old.Present && scanned.Contains(old.Source))
            {
                var gone = old with { Present = false, LastChanged = now };
                state.Add(gone);
                changes.Add(new GameChange(GameChangeKind.Removed, gone));
            }
            else
            {
                state.Add(old);
            }
        }
        return (state, changes);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.Ordinal);
}

/// <summary>Modular's record of every game installation, whatever its source (<c>game_install</c>, schema v12).</summary>
public sealed class GameRegistry(ModularDatabase database)
{
    public async Task<IReadOnlyList<RegisteredGame>> ListAsync(bool presentOnly = false, CancellationToken ct = default)
    {
        var connection = await database.GetConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM game_install" + (presentOnly ? " WHERE present = 1" : "") + " ORDER BY display_name COLLATE NOCASE";
        var list = new List<RegisteredGame>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add(Read(reader));
        return list;
    }

    /// <summary>Reconciles <paramref name="observed"/> against the registry and stores the result.</summary>
    public async Task<IReadOnlyList<GameChange>> ApplyAsync(
        IReadOnlyList<ObservedGame> observed, IReadOnlySet<GameSource> scanned, CancellationToken ct = default)
    {
        var known = await ListAsync(ct: ct);
        var (state, changes) = GameReconciler.Reconcile(known, observed, scanned, DateTimeOffset.UtcNow);
        var dirty = state.Where(s => !known.Contains(s)).ToList();
        if (dirty.Count == 0)
            return changes;

        var connection = await database.GetConnectionAsync();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        foreach (var g in dirty)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = $"""
                INSERT INTO game_install ({Columns}) VALUES ($id, $source, $sourceId, $name, $path, $library, $key, $size, $build, $full, $prefix, $present, $first, $last, $changed)
                ON CONFLICT(install_id) DO UPDATE SET source = $source, source_id = $sourceId, display_name = $name, install_path = $path,
                    library_root = $library, game_key = $key, size_bytes = $size, build_id = $build, fully_installed = $full,
                    proton_prefix = $prefix, present = $present, last_seen_utc = $last, last_changed_utc = $changed
                """;
            cmd.Parameters.AddWithValue("$id", g.InstallId);
            cmd.Parameters.AddWithValue("$source", g.Source.ToString());
            cmd.Parameters.AddWithValue("$sourceId", g.SourceId);
            cmd.Parameters.AddWithValue("$name", g.DisplayName);
            cmd.Parameters.AddWithValue("$path", g.InstallPath);
            cmd.Parameters.AddWithValue("$library", (object?)g.LibraryRoot ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$key", (object?)g.GameKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$size", g.SizeBytes);
            cmd.Parameters.AddWithValue("$build", (object?)g.BuildId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$full", g.FullyInstalled ? 1 : 0);
            cmd.Parameters.AddWithValue("$prefix", (object?)g.ProtonPrefix ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$present", g.Present ? 1 : 0);
            cmd.Parameters.AddWithValue("$first", g.FirstSeen.ToString("o"));
            cmd.Parameters.AddWithValue("$last", g.LastSeen.ToString("o"));
            cmd.Parameters.AddWithValue("$changed", g.LastChanged.ToString("o"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return changes;
    }

    private const string Columns =
        "install_id, source, source_id, display_name, install_path, library_root, game_key, size_bytes, build_id, " +
        "fully_installed, proton_prefix, present, first_seen_utc, last_seen_utc, last_changed_utc";

    private static RegisteredGame Read(SqliteDataReader r) => new(
        r.GetString(0), Enum.TryParse<GameSource>(r.GetString(1), out var source) ? source : GameSource.Manual, r.GetString(2),
        r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6),
        r.GetInt64(7), r.IsDBNull(8) ? null : r.GetString(8), r.GetInt32(9) != 0, r.IsDBNull(10) ? null : r.GetString(10),
        r.GetInt32(11) != 0, Parse(r.GetString(12)), Parse(r.GetString(13)), Parse(r.GetString(14)));

    private static DateTimeOffset Parse(string s) => DateTimeOffset.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
}
