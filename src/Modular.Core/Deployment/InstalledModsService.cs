using Modular.Core.Installers;

namespace Modular.Core.Deployment;

/// <summary>A mod installed for a game, as every front end lists it.</summary>
/// <param name="Name">Its display name: the name it was installed under, or its id when it has none.</param>
public sealed record InstalledMod(string GameKey, string ModId, string Name, bool Enabled, string? InstallerId, DateTimeOffset? InstalledAt);

/// <summary>What enabling or disabling mods did.</summary>
/// <param name="Deployment">The redeploy, when something changed.</param>
/// <param name="Unknown">Requested ids that aren't installed for the game; nothing is changed when there are any.</param>
/// <param name="AlreadySet">Names of the requested mods that were already in that state.</param>
public sealed record ModToggleResult(DeploymentResult? Deployment, IReadOnlyList<string> Unknown, IReadOnlyList<string> AlreadySet, int Changed, string? Error = null)
{
    public bool Success => Error is null && Unknown.Count == 0 && Deployment?.Success != false;
}

/// <summary>
/// A game's installed mods, for every front end: listing them by name, enabling or disabling
/// them, and removing them. The game page, the Mod Manager and the command line all go
/// through here, so they show the same names and act the same way.
/// </summary>
public sealed class InstalledModsService(ModInstallationService install)
{
    /// <summary>The name a mod is shown by: the one it was installed under, or its id.</summary>
    public static string NameOf(GameModRecord mod) => string.IsNullOrWhiteSpace(mod.DisplayName) ? mod.ModId : mod.DisplayName!;

    /// <summary>The game's mods in install order.</summary>
    public async Task<IReadOnlyList<InstalledMod>> ListAsync(string gameKey, CancellationToken ct = default) =>
        (await install.Deployment.Mods.ListAsync(gameKey, enabledOnly: false, ct))
            .Select(m => new InstalledMod(m.GameKey, m.ModId, NameOf(m), m.Enabled, m.InstallerId,
                m.InstalledAtUtc is { } at && DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null))
            .ToList();

    /// <summary>
    /// Enables or disables mods and redeploys the game once. Ids that aren't installed stop it
    /// before anything changes; mods already in that state are left as they are.
    /// </summary>
    /// <param name="gameRef">The game: key, Steam app id, name or install path.</param>
    /// <param name="modIds">The mods to change; every mod of the game when null.</param>
    public async Task<ModToggleResult> SetEnabledAsync(string gameRef, IReadOnlyCollection<string>? modIds, bool enabled, CancellationToken ct = default)
    {
        var installation = await install.Deployment.ResolveInstallationAsync(gameRef, ct);
        if (installation is null)
            return new ModToggleResult(null, [], [], 0, $"The game \"{gameRef}\" could not be found.");

        var known = await install.Deployment.Mods.ListAsync(installation.GameKey, enabledOnly: false, ct);
        var requested = modIds?.ToList() ?? known.Select(m => m.ModId).ToList();
        var unknown = requested.Where(id => !known.Any(m => string.Equals(m.ModId, id, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unknown.Count > 0)
            return new ModToggleResult(null, unknown, [], 0);

        var already = known.Where(m => m.Enabled == enabled && requested.Contains(m.ModId, StringComparer.OrdinalIgnoreCase))
            .Select(NameOf).ToList();
        var changing = requested.Count - already.Count;
        if (changing == 0)
            return new ModToggleResult(null, [], already, 0);

        var result = await install.Deployment.SetEnabledAsync(installation, requested, enabled, ct);
        return new ModToggleResult(result, [], already, result.Success ? changing : 0, result.Success ? null : result.Error ?? "The redeploy failed.");
    }

    /// <summary>Uninstalls a mod from a game and redeploys it.</summary>
    /// <param name="gameRef">The game: key, Steam app id, name or install path.</param>
    public Task<ModUninstallResult> RemoveAsync(string gameRef, string modId, CancellationToken ct = default) =>
        install.UninstallModAsync(gameRef, modId, ct);
}
