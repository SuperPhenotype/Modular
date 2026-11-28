using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Modular.Core.Depots;
using Modular.Core.Profiles;
using Modular.Core.Security;
using Modular.Core.Steam;
using Modular.Gui.Services;

namespace Modular.Gui.ViewModels;

/// <summary>One profile in a game's list.</summary>
public sealed class GameProfileRow(GameProfile profile, bool isActive, int modCount, BuildStamp? build)
{
    public GameProfile Profile { get; } = profile;
    public string Name => Profile.Name;
    public bool IsActive { get; } = isActive;
    public bool CanSwitch => !IsActive;
    public string Details => string.Join(" · ", new[]
    {
        modCount == 1 ? "1 mod" : $"{modCount} mods",
        build is not null ? build.Label : null,
        $"saved {Profile.UpdatedAt.LocalDateTime:yyyy-MM-dd HH:mm}",
    }.Where(x => x is not null));
}

/// <summary>
/// A game's profiles on its page: named loadouts over its snapshots. Switching saves the
/// loadout being left into its profile and restores the other; when that profile was set up on
/// another game build, it offers to switch the game's version too.
/// </summary>
public partial class GameProfilesViewModel : ViewModelBase
{
    private readonly Func<Task<ProfileGame?>> _game;
    private readonly GameProfileService? _profiles;
    private readonly Modular.Core.Snapshots.SnapshotManager? _snapshots;
    private readonly IDialogService? _dialogs;
    private readonly Action? _onModsChanged;

    public ObservableCollection<GameProfileRow> Profiles { get; } = new();

    [ObservableProperty] private string _activeText = "Loading profiles…";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _isBusy;

    /// <summary>The build the active profile was set up on, when the game is on another.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBuildOffer))]
    private BuildStamp? _buildOffer;

    [ObservableProperty] private string _buildOfferText = "";

    public bool HasBuildOffer => BuildOffer is not null;

    public bool HasProfiles => Profiles.Count > 0;

    // Designer constructor
    public GameProfilesViewModel() : this(() => Task.FromResult<ProfileGame?>(null), null, null, null, null)
    {
        ActiveText = "On profile Solo";
    }

    public GameProfilesViewModel(Func<Task<ProfileGame?>> game, GameProfileService? profiles,
        Modular.Core.Snapshots.SnapshotManager? snapshots, IDialogService? dialogs, Action? onModsChanged)
    {
        _game = game;
        _profiles = profiles;
        _snapshots = snapshots;
        _dialogs = dialogs;
        _onModsChanged = onModsChanged;
        if (profiles is not null)
            _ = RefreshAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_profiles is null || _snapshots is null)
            return;
        try
        {
            var game = await _game();
            if (game is null)
            {
                ActiveText = "Profiles start once a mod is installed for this game.";
                Profiles.Clear();
                OnPropertyChanged(nameof(HasProfiles));
                return;
            }
            var (active, rows) = await Task.Run(async () =>
            {
                var current = await _profiles.GetActiveAsync(game.GameKey);
                var list = new List<GameProfileRow>();
                foreach (var p in await _profiles.ListAsync(game.GameKey))
                {
                    var snapshot = p.SnapshotId is null ? null : await _snapshots.GetSnapshotAsync(p.SnapshotId);
                    list.Add(new GameProfileRow(p, p.ProfileId == current?.ProfileId, snapshot?.ModCount ?? 0, snapshot?.Build));
                }
                return (current, list);
            });
            Profiles.Clear();
            foreach (var row in rows)
                Profiles.Add(row);
            OnPropertyChanged(nameof(HasProfiles));
            ActiveText = active is null
                ? Profiles.Count == 0
                    ? "No profiles yet. Save the current mods as one (say \"Solo\"), then make others for other playthroughs."
                    : "Not on a profile: the current mods aren't saved to one."
                : $"On profile {active.Name}. Changes you make are saved into it when you switch away.";
        }
        catch (Exception ex)
        {
            Message = $"Couldn't read profiles: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task NewProfileAsync()
    {
        if (_profiles is null || _dialogs is null || IsBusy || await _game() is not { } game)
            return;
        var name = await _dialogs.ShowInputAsync("New profile",
            "Name for a profile of the mods as they are now (e.g. Solo, Family multiplayer):", "Solo");
        if (string.IsNullOrWhiteSpace(name))
            return;
        await RunAsync("Saving the profile…", async () =>
        {
            // The loadout being left keeps its changes, as when switching.
            var profile = await Task.Run(async () =>
            {
                await _profiles.SaveActiveAsync(game);
                return await _profiles.CreateFromCurrentAsync(game, name);
            });
            return $"Saved the current mods as profile {profile.Name}; you're on it now.";
        });
    }

    [RelayCommand]
    private async Task SaveNowAsync()
    {
        if (_profiles is null || await _game() is not { } game)
            return;
        await RunAsync("Saving…", async () =>
            await Task.Run(() => _profiles.SaveActiveAsync(game)) is { } p ? $"Saved the current mods into {p.Name}." : "Not on a profile.");
    }

    [RelayCommand]
    private async Task SwitchToAsync(GameProfileRow? row)
    {
        if (_profiles is null || row is null || row.IsActive || IsBusy || await _game() is not { } game)
            return;
        if (_dialogs is not null && !await _dialogs.ShowConfirmationAsync("Switch profile",
                $"Switch {game.Name} to profile {row.Name}?\n\nThe mods as they are now are saved into the current profile first, " +
                "so you can come back to them exactly as they are."))
            return;

        await RunAsync($"Switching to {row.Name}…", async () =>
        {
            using var gate = await InstallGate.EnterAsync($"switching {game.Name} to profile {row.Name}", m => Message = m);
            // The Progress is made here, on the UI thread, so its reports come back to it.
            var progress = new Progress<Modular.Sdk.Installers.InstallProgress>(p => Message = p.CurrentOperation ?? Message);
            var result = await Task.Run(() => _profiles.SwitchAsync(game, row.Profile.ProfileId, progress));
            _onModsChanged?.Invoke();
            BuildOffer = result.BuildDiffers ? result.ProfileBuild : null;
            BuildOfferText = result.BuildDiffers
                ? $"{row.Name} was set up on {result.ProfileBuild!.Label}; the game is on {result.CurrentBuild!.Label}. Switch the game's version too?"
                : "";
            var text = $"On profile {row.Name}." + (result.Left is { } left ? $" {left.Name} is saved as you left it." : "");
            return result.Success ? text : text + " Some mods couldn't come back: " + string.Join("; ", result.Errors);
        });
    }

    /// <summary>Switches the game to the build the active profile was set up on.</summary>
    [RelayCommand]
    private async Task SwitchBuildAsync()
    {
        if (BuildOffer is not { } build || IsBusy || await _game() is not { AppId: > 0 } game)
            return;
        var switcher = new GameVersionSwitcher(new DepotVersionService());
        try
        {
            IsBusy = true;
            Message = "Working out what that build needs…";
            await using var session = await SteamSession.OpenStoredAsync(new SteamAccountStore(new DefaultSecretStore()), default);
            var client = new SteamDepotClient(session);
            var plan = await switcher.PlanAsync((uint)game.AppId, GameVersionSwitcher.TargetFor(build), client);
            IsBusy = false;
            if (_dialogs is not null && !await _dialogs.ShowConfirmationAsync("Switch version",
                    $"Switch {game.Name} to {build.Label}?\n\nDownload: {plan.DownloadBytes / 1e6:F0} MB; {plan.Items.Sum(i => i.Plan.Files.Count)} file(s) change.\n" +
                    "Steam must be closed for the last step; Modular downloads first and asks you to close it then."))
                return;
            IsBusy = true;
            using var gate = await InstallGate.EnterAsync($"switching {game.Name}'s version", m => Message = m);
            var outcome = await switcher.RunAsync(plan, session, client, new VersionSwitchOptions(), new Progress<string>(m => Message = m));
            Message = outcome.Applied ? outcome.Summary : outcome.Summary + " Finish it under Versions.";
            if (outcome.Applied)
                BuildOffer = null;
        }
        catch (Exception ex) when (ex is DepotOperationException or SteamNotLoggedInException or SteamLogOnException
                                       or SteamDisconnectedException or DepotAccessException or InvalidOperationException or IOException)
        {
            Message = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task RenameAsync(GameProfileRow? row)
    {
        if (_profiles is null || _dialogs is null || row is null)
            return;
        var name = await _dialogs.ShowInputAsync("Rename profile", "New name:", row.Name);
        if (string.IsNullOrWhiteSpace(name) || name == row.Name)
            return;
        await RunAsync("Renaming…", async () => $"Renamed to {(await Task.Run(() => _profiles.RenameAsync(row.Profile.ProfileId, name))).Name}.");
    }

    [RelayCommand]
    private async Task DeleteAsync(GameProfileRow? row)
    {
        if (_profiles is null || row is null)
            return;
        if (_dialogs is not null && !await _dialogs.ShowConfirmationAsync("Delete profile",
                $"Delete profile {row.Name}? Its saved states stay in the snapshot history, and the game's mods aren't touched."))
            return;
        await RunAsync("Deleting…", async () =>
        {
            await Task.Run(() => _profiles.DeleteAsync(row.Profile.ProfileId));
            return $"Deleted profile {row.Name}.";
        });
    }

    private async Task RunAsync(string doing, Func<Task<string>> action)
    {
        if (IsBusy)
            return;
        IsBusy = true;
        Message = doing;
        try
        {
            Message = await action();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            Message = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
        await RefreshAsync();
    }
}
