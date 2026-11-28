using System.ComponentModel;
using Modular.Cli.Commands.Deployment;
using Modular.Cli.Commands.Steam;
using Modular.Cli.Infrastructure;
using Modular.Cli.UI;
using Modular.Core.Database;
using Modular.Core.Depots;
using Modular.Core.Installers;
using Modular.Core.Profiles;
using Modular.Core.Snapshots;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Modular.Cli.Commands.Profile;

/// <summary>Settings every profile command shares.</summary>
public class ProfileGameSettings : CommandSettings
{
    [CommandOption("--game <GAME>")]
    [Description("Steam AppID, NexusMods slug, display name or install path")]
    public string Game { get; init; } = string.Empty;

    [CommandOption("--verbose")]
    [Description("Enable verbose output")]
    public bool Verbose { get; init; }

    public override ValidationResult Validate() =>
        string.IsNullOrWhiteSpace(Game) ? ValidationResult.Error("--game is required.") : ValidationResult.Success();
}

/// <summary>Settings for commands that name a profile.</summary>
public class NamedProfileSettings : ProfileGameSettings
{
    [CommandArgument(0, "<PROFILE>")]
    [Description("Profile name")]
    public string Profile { get; init; } = string.Empty;
}

/// <summary>Resolves the game and opens the profile service for a command.</summary>
internal sealed class ProfileContext : IAsyncDisposable
{
    private ProfileContext(ModularDatabase db, GameProfileService profiles, SnapshotManager snapshots, ProfileGame game)
    {
        Database = db;
        Profiles = profiles;
        Snapshots = snapshots;
        Game = game;
    }

    public ModularDatabase Database { get; }
    public GameProfileService Profiles { get; }
    public SnapshotManager Snapshots { get; }
    public ProfileGame Game { get; }

    public static async Task<ProfileContext?> OpenAsync(ProfileGameSettings settings)
    {
        var services = await RuntimeServices.InitializeMinimalAsync(settings.Verbose);
        var db = await DeployCommand.OpenDatabaseAsync();
        var snapshots = new SnapshotManager(db, new ChangesetManager(db))
        {
            Reacquirer = new Modular.Core.Downloads.ArchiveReacquirer(services.CreateBackendRegistry())
        };
        var install = services.CreateInstallationService(db);
        var installation = await install.Deployment.ResolveInstallationAsync(settings.Game);
        if (installation is null)
        {
            AnsiConsole.MarkupLine($"[red]Could not resolve game:[/] {Markup.Escape(settings.Game)}");
            await db.DisposeAsync();
            return null;
        }
        var game = new ProfileGame(installation.GameKey, installation.SteamAppId ?? 0,
            installation.DisplayName ?? installation.GameId, installation.InstallPath);
        return new ProfileContext(db, new GameProfileService(db, snapshots, install), snapshots, game);
    }

    public async Task<GameProfile?> FindAsync(string name)
    {
        var profile = await Profiles.FindAsync(Game.GameKey, name);
        if (profile is null)
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(Game.Name)} has no profile named[/] {Markup.Escape(name)}. See: modular profile list --game {Markup.Escape(Game.GameKey)}");
        return profile;
    }

    public ValueTask DisposeAsync() => Database.DisposeAsync();
}

/// <summary><c>modular profile list</c>: a game's profiles, and which one it's on.</summary>
public sealed class ProfileListCommand : AsyncCommand<ProfileGameSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ProfileGameSettings settings)
    {
        await using var ctx = await ProfileContext.OpenAsync(settings);
        if (ctx is null)
            return 1;
        var profiles = await ctx.Profiles.ListAsync(ctx.Game.GameKey);
        var active = await ctx.Profiles.GetActiveAsync(ctx.Game.GameKey);
        if (profiles.Count == 0)
        {
            AnsiConsole.MarkupLine($"{Markup.Escape(ctx.Game.Name)} has no profiles. Save the current mods as one: modular profile create Solo --game {Markup.Escape(ctx.Game.GameKey)}");
            return 0;
        }
        var table = new Table().AddColumns("", "Profile", "Mods", "Build", "Saved");
        foreach (var p in profiles)
        {
            var snapshot = p.SnapshotId is null ? null : await ctx.Snapshots.GetSnapshotAsync(p.SnapshotId);
            table.AddRow(p.ProfileId == active?.ProfileId ? "[green]●[/]" : "", Markup.Escape(p.Name),
                (snapshot?.ModCount ?? 0).ToString(), Markup.Escape(snapshot?.Build?.Label ?? "—"), p.UpdatedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm"));
        }
        AnsiConsole.Write(table);
        AnsiConsole.MarkupLine(active is null ? "[grey]Not on a profile.[/]" : $"[grey]On {Markup.Escape(active.Name)}; changes are saved into it when you switch away.[/]");
        return 0;
    }
}

/// <summary><c>modular profile create</c>: saves the current mods as a profile and puts the game on it.</summary>
public sealed class ProfileCreateCommand : AsyncCommand<ProfileCreateCommand.Settings>
{
    public sealed class Settings : NamedProfileSettings
    {
        [CommandOption("--from-snapshot <ID>")]
        [Description("Start the profile from this snapshot instead of the current mods (the game isn't changed)")]
        public string? Snapshot { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        await using var ctx = await ProfileContext.OpenAsync(settings);
        if (ctx is null)
            return 1;
        try
        {
            if (settings.Snapshot is { } snapshot)
            {
                var made = await ctx.Profiles.CreateFromSnapshotAsync(ctx.Game.GameKey, snapshot, settings.Profile);
                LiveProgressDisplay.ShowSuccess($"Made profile {made.Name} from snapshot {snapshot}. Switch to it: modular profile switch \"{made.Name}\" --game {ctx.Game.GameKey}");
                return 0;
            }
            await ctx.Profiles.SaveActiveAsync(ctx.Game);
            var profile = await ctx.Profiles.CreateFromCurrentAsync(ctx.Game, settings.Profile);
            LiveProgressDisplay.ShowSuccess($"Saved the current mods as profile {profile.Name}; {ctx.Game.Name} is on it now.");
            return 0;
        }
        catch (InvalidOperationException ex)
        {
            LiveProgressDisplay.ShowError(ex.Message);
            return 1;
        }
    }
}

/// <summary><c>modular profile switch</c>: saves the profile being left and restores another.</summary>
public sealed class ProfileSwitchCommand : AsyncCommand<ProfileSwitchCommand.Settings>
{
    public sealed class Settings : NamedProfileSettings
    {
        [CommandOption("--with-version")]
        [Description("Also switch the game to the build the profile was set up on (downloads it; Steam must be closed to finish; needs steam login)")]
        public bool WithVersion { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        using var cts = ConsoleCancellation.Create();
        await using var ctx = await ProfileContext.OpenAsync(settings);
        if (ctx is null || await ctx.FindAsync(settings.Profile) is not { } profile)
            return 1;
        try
        {
            var result = await ctx.Profiles.SwitchAsync(ctx.Game, profile.ProfileId,
                new Progress<Modular.Sdk.Installers.InstallProgress>(p => AnsiConsole.MarkupLine($"[grey]{Markup.Escape(p.CurrentOperation ?? "")}[/]")), cts.Token);
            foreach (var error in result.Errors)
                AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(error)}[/]");
            AnsiConsole.MarkupLine($"On profile [bold]{Markup.Escape(profile.Name)}[/]." +
                (result.Left is { } left ? $" {Markup.Escape(left.Name)} is saved as you left it." : ""));

            if (result.BuildDiffers)
            {
                AnsiConsole.MarkupLine($"{Markup.Escape(profile.Name)} was set up on {Markup.Escape(result.ProfileBuild!.Label)}; the game is on {Markup.Escape(result.CurrentBuild!.Label)}.");
                if (!settings.WithVersion)
                {
                    AnsiConsole.MarkupLine($"[grey]Switch the version too: modular profile switch \"{Markup.Escape(profile.Name)}\" --game {Markup.Escape(ctx.Game.GameKey)} --with-version[/]");
                }
                else
                {
                    var switcher = new GameVersionSwitcher(new DepotVersionService());
                    await using var session = await Modular.Core.Steam.SteamSession.OpenStoredAsync(
                        new Modular.Core.Steam.SteamAccountStore(new Modular.Core.Security.DefaultSecretStore()), cts.Token);
                    var client = new SteamDepotClient(session);
                    var plan = await switcher.PlanAsync((uint)ctx.Game.AppId, GameVersionSwitcher.TargetFor(result.ProfileBuild), client, cts.Token);
                    AnsiConsole.MarkupLine($"Downloading {plan.DownloadBytes / 1e6:F0} MB ({plan.Items.Sum(i => i.Plan.Files.Count)} file(s) change)...");
                    var outcome = await switcher.RunAsync(plan, session, client, new VersionSwitchOptions(),
                        new Progress<string>(m => AnsiConsole.MarkupLine($"[grey]{Markup.Escape(m)}[/]")), cts.Token);
                    AnsiConsole.MarkupLine(Markup.Escape(outcome.Applied ? outcome.Summary : outcome.Summary + $" Then: modular depot swap {ctx.Game.AppId}"));
                }
            }
            return result.Success ? 0 : 1;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DepotOperationException or Modular.Core.Steam.SteamNotLoggedInException
                                       or Modular.Core.Steam.SteamLogOnException or Modular.Core.Steam.SteamDisconnectedException)
        {
            LiveProgressDisplay.ShowError(ex.Message);
            return 1;
        }
    }
}

/// <summary><c>modular profile save</c>: saves the current mods into the active profile now.</summary>
public sealed class ProfileSaveCommand : AsyncCommand<ProfileGameSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, ProfileGameSettings settings)
    {
        await using var ctx = await ProfileContext.OpenAsync(settings);
        if (ctx is null)
            return 1;
        if (await ctx.Profiles.SaveActiveAsync(ctx.Game) is not { } profile)
        {
            LiveProgressDisplay.ShowError($"{ctx.Game.Name} isn't on a profile. Make one: modular profile create <name> --game {ctx.Game.GameKey}");
            return 1;
        }
        LiveProgressDisplay.ShowSuccess($"Saved the current mods into {profile.Name}.");
        return 0;
    }
}

/// <summary><c>modular profile attach</c>: makes a snapshot a profile's state.</summary>
public sealed class ProfileAttachCommand : AsyncCommand<ProfileAttachCommand.Settings>
{
    public sealed class Settings : NamedProfileSettings
    {
        [CommandOption("--snapshot <ID>")]
        [Description("The snapshot the profile should come back as")]
        public string Snapshot { get; init; } = string.Empty;

        public override ValidationResult Validate() =>
            string.IsNullOrWhiteSpace(Snapshot) ? ValidationResult.Error("--snapshot is required.") : base.Validate();
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        await using var ctx = await ProfileContext.OpenAsync(settings);
        if (ctx is null || await ctx.FindAsync(settings.Profile) is not { } profile)
            return 1;
        try
        {
            await ctx.Profiles.AttachSnapshotAsync(profile.ProfileId, settings.Snapshot);
            LiveProgressDisplay.ShowSuccess($"Profile {profile.Name} is now snapshot {settings.Snapshot}. Switch to it to put it in place.");
            return 0;
        }
        catch (InvalidOperationException ex)
        {
            LiveProgressDisplay.ShowError(ex.Message);
            return 1;
        }
    }
}

/// <summary><c>modular profile rename</c>.</summary>
public sealed class ProfileRenameCommand : AsyncCommand<ProfileRenameCommand.Settings>
{
    public sealed class Settings : NamedProfileSettings
    {
        [CommandArgument(1, "<NEW-NAME>")]
        public string NewName { get; init; } = string.Empty;
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        await using var ctx = await ProfileContext.OpenAsync(settings);
        if (ctx is null || await ctx.FindAsync(settings.Profile) is not { } profile)
            return 1;
        try
        {
            LiveProgressDisplay.ShowSuccess($"Renamed to {(await ctx.Profiles.RenameAsync(profile.ProfileId, settings.NewName)).Name}.");
            return 0;
        }
        catch (InvalidOperationException ex)
        {
            LiveProgressDisplay.ShowError(ex.Message);
            return 1;
        }
    }
}

/// <summary><c>modular profile delete</c>: its snapshots stay; the game's mods aren't touched.</summary>
public sealed class ProfileDeleteCommand : AsyncCommand<NamedProfileSettings>
{
    public override async Task<int> ExecuteAsync(CommandContext context, NamedProfileSettings settings)
    {
        await using var ctx = await ProfileContext.OpenAsync(settings);
        if (ctx is null || await ctx.FindAsync(settings.Profile) is not { } profile)
            return 1;
        await ctx.Profiles.DeleteAsync(profile.ProfileId);
        LiveProgressDisplay.ShowSuccess($"Deleted profile {profile.Name}. Its saved states stay in the snapshot history.");
        return 0;
    }
}
