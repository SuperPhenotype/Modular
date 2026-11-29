using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Modular.Core.Database;
using Modular.Core.Games;
using Modular.Core.Installers;
using Modular.Core.Profiles;
using Modular.Core.Snapshots;
using Modular.Gui.Services;

namespace Modular.Gui.ViewModels;

/// <summary>A game in the profiles page's game picker.</summary>
public sealed record ProfileGameOption(string Label, ProfileGame Game)
{
    public override string ToString() => Label;
}

/// <summary>
/// Settings → Profiles: every game's profiles in one place. Pick a game, then save its current
/// mod configuration as a profile or activate one of its profiles.
/// </summary>
public partial class SettingsProfilesViewModel : ViewModelBase
{
    private readonly GameProfileService? _profiles;
    private readonly SnapshotManager? _snapshots;
    private readonly ModInstallationService? _install;
    private readonly GameLibraryService? _library;
    private readonly IDialogService? _dialogs;

    public ObservableCollection<ProfileGameOption> Games { get; } = new();

    [ObservableProperty] private ProfileGameOption? _selectedGame;
    [ObservableProperty] private GameProfilesViewModel? _profilesForGame;
    [ObservableProperty] private string _message = "Loading games…";

    // Designer constructor
    public SettingsProfilesViewModel()
    {
        Message = "";
    }

    public SettingsProfilesViewModel(ModularDatabase database, SnapshotManager snapshots, ModInstallationService install, IDialogService dialogs)
    {
        _snapshots = snapshots;
        _install = install;
        _dialogs = dialogs;
        _profiles = new GameProfileService(database, snapshots, install);
        _library = new GameLibraryService(database, install.ModuleRegistry);
        _ = LoadGamesAsync();
    }

    partial void OnSelectedGameChanged(ProfileGameOption? value)
    {
        ProfilesForGame = value is null || _profiles is null
            ? null
            : new GameProfilesViewModel(() => Task.FromResult<ProfileGame?>(value.Game), _profiles, _snapshots, _dialogs, onModsChanged: null);
    }

    /// <summary>The games Modular manages mods for, from the game registry; reloaded each time the page opens.</summary>
    public async Task LoadGamesAsync()
    {
        if (_library is null || _install is null)
            return;
        try
        {
            var options = await Task.Run(async () =>
            {
                await _library.RefreshAsync();
                var withMods = (await _install.Deployment.Mods.ListGameKeysAsync()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return (await _library.ListAsync())
                    .Where(g => g.GameKey is { } key && withMods.Contains(key))
                    .Select(g => new ProfileGameOption(g.DisplayName,
                        new ProfileGame(g.GameKey!, g.Source == GameSource.Steam && int.TryParse(g.SourceId, out var appId) ? appId : 0,
                            g.DisplayName, g.InstallPath)))
                    .GroupBy(o => o.Game.GameKey, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.First())
                    .OrderBy(o => o.Label, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            });
            var keep = SelectedGame?.Game.GameKey;
            Games.Clear();
            foreach (var option in options)
                Games.Add(option);
            SelectedGame = Games.FirstOrDefault(g => g.Game.GameKey == keep) ?? Games.FirstOrDefault();
            Message = Games.Count == 0 ? "Profiles become available once a mod is installed for a game." : "";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            Message = $"Games could not be loaded: {ex.Message}";
        }
    }
}
