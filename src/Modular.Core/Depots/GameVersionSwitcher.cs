using Modular.Core.Steam;

namespace Modular.Core.Depots;

/// <summary>How a version switch finishes.</summary>
/// <param name="TellSteamCurrent">For a build no branch serves: tell Steam it's current, so Play launches it.</param>
/// <param name="LockOlder">After a downgrade: hard-lock the build's files so Steam can't overwrite them.</param>
public sealed record VersionSwitchOptions(bool TellSteamCurrent = true, bool LockOlder = true);

/// <summary>What a version switch did.</summary>
/// <param name="Applied">The game is on the new build; false when it is downloaded and waits for Steam to close.</param>
public sealed record VersionSwitchOutcome(bool Applied, BuildPin? Pin, IReadOnlyList<string> Notes)
{
    public string Summary => string.Join(" ", Notes);
}

/// <summary>
/// Switches a Steam game to another build from start to end, for any front end: download
/// (stage) the target, swap it in once Steam is closed, then hold it there: pinned to an
/// official branch that serves the build when there is one, otherwise with Steam told it's
/// current, and locked after a downgrade.
/// </summary>
public sealed class GameVersionSwitcher(DepotVersionService service)
{
    public DepotVersionService Service { get; } = service;

    /// <summary>The target that brings a recorded build back: its exact manifests.</summary>
    public static VersionTarget TargetFor(BuildStamp stamp) => VersionTarget.ForManifests(stamp.Depots);

    /// <summary>What switching to <paramref name="target"/> downloads; nothing changes yet.</summary>
    public Task<StagePlanResult> PlanAsync(uint appId, VersionTarget target, SteamDepotClient client, CancellationToken ct = default) =>
        Service.PlanStageAsync(appId, target, client, ct: ct);

    /// <summary>
    /// Downloads the plan and, when Steam is closed, swaps it in (<see cref="FinishAsync"/>).
    /// With Steam running the download is kept, and the switch finishes later.
    /// </summary>
    public async Task<VersionSwitchOutcome> RunAsync(StagePlanResult plan, SteamSession session, SteamDepotClient client,
        VersionSwitchOptions options, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (plan.Items.Count == 0)
            return new VersionSwitchOutcome(true, Service.Pins.Load(plan.AppId), ["That build is already installed."]);

        await Service.StageAsync(plan, session, new Progress<(uint DepotId, long Done, long Total)>(p =>
            progress?.Report($"Downloading depot {p.DepotId}: {100.0 * p.Done / Math.Max(1, p.Total):F0}%")), ct);
        if (Service.SteamRunning)
            return new VersionSwitchOutcome(false, null, ["The build is downloaded and verified. Close Steam (Steam → Exit), then finish the switch."]);
        return await FinishAsync(plan.AppId, client, options, progress, ct);
    }

    /// <summary>Swaps a downloaded build in and holds it there. Needs Steam closed.</summary>
    /// <param name="client">For pinning to a branch or telling Steam it's current; without one the build is only pinned.</param>
    public async Task<VersionSwitchOutcome> FinishAsync(uint appId, SteamDepotClient? client, VersionSwitchOptions options,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var swap = await Service.PrepareSwapAsync(appId, ct: ct);
        var pin = await Service.ApplySwapAsync(swap, progress, ct);
        var notes = new List<string> { "Switched and pinned." };

        if (swap.Staged.Branch is null && client is not null)
        {
            if (await Service.FindBranchForPinAsync(appId, client, ct) is { } branch)
            {
                pin = await Service.PinAsync(appId, branch.Name, asCurrent: false, client, ct);
                notes.Add($"Pinned to Steam's branch \"{branch.Name}\", which serves this build, so Steam keeps it by itself.");
            }
            else if (options.TellSteamCurrent)
            {
                pin = await Service.PinAsync(appId, null, asCurrent: true, client, ct);
                notes.Add("Steam is told it's current, so Play launches this build.");
            }
        }

        if (swap.IsDowngrade && options.LockOlder && !pin.Locked)
        {
            await Service.SetLockAsync(appId, locked: true, ct);
            pin = pin with { Locked = true };
            notes.Add("Files locked.");
        }
        return new VersionSwitchOutcome(true, pin, notes);
    }
}
