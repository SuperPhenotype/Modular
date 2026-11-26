using Modular.Sdk.Archives;
using Modular.Sdk.Installers;

namespace Modular.Core.Installers.Unreal;

/// <summary>
/// Works out where each file of an Unreal Engine 4 mod archive goes, for a game whose
/// project folder is <see cref="ProjectFolder"/> (<c>ScarsAbove</c> for Scars Above).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>.pak</c> mods (with their <c>.utoc</c>/<c>.ucas</c>/<c>.sig</c>) go to
/// <c>Content/Paks/~mods/</c>; Blueprint mods from a <c>LogicMods/</c> folder go to
/// <c>Content/Paks/LogicMods/</c>.</item>
/// <item>UE4SS (the folder holding <c>UE4SS.dll</c>, with its proxy DLL) goes to
/// <c>Binaries/Win64/</c>; a UE4SS mod (a folder with <c>Scripts/main.lua</c> or
/// <c>dlls/main.dll</c>) to <c>Binaries/Win64/ue4ss/Mods/&lt;name&gt;/</c>.</item>
/// <item>3DMigoto (the folder holding <c>d3dx.ini</c>, 64-bit when both are present) and its
/// <c>ShaderFixes/</c> and <c>ShaderCache/</c>, and known proxy DLLs, go to <c>Binaries/Win64/</c>.</item>
/// <item>Anything already laid out from the project folder keeps its place.</item>
/// </list>
/// When the archive holds several paks that replace the same assets (versions of one mod),
/// the user picks one (<see cref="UnrealInstallLayout.Choices"/>).
/// </remarks>
public sealed class UnrealArchiveAnalyzer(string projectFolder)
{
    public string ProjectFolder { get; } = projectFolder;

    public string ModsPaks => $"{ProjectFolder}/Content/Paks/~mods/";
    public string LogicMods => $"{ProjectFolder}/Content/Paks/LogicMods/";
    public string Win64 => $"{ProjectFolder}/Binaries/Win64/";
    public string Ue4ssMods => $"{ProjectFolder}/Binaries/Win64/ue4ss/Mods/";

    private static readonly string[] PakCompanions = [".utoc", ".ucas", ".sig"];

    private static readonly HashSet<string> ProxyDlls = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwmapi.dll", "xinput1_3.dll", "dxgi.dll", "d3d11.dll", "dinput8.dll", "version.dll", "winmm.dll",
    };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".html", ".htm", ".pdf", ".rtf", ".url", ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp",
    };

    /// <summary>Programs that inject themselves into a running game: tools, not mods.</summary>
    private static readonly HashSet<string> InjectorTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "UuuClient.exe", "UniversalUE4Unlocker.dll",
    };

    /// <param name="entries">The archive's entries.</param>
    /// <param name="readPakAssets">Lists a pak entry's assets (see <see cref="UnrealPakIndex"/>); used only when the archive has several paks.</param>
    /// <param name="selections">Answers to earlier choices, by choice id.</param>
    public UnrealInstallLayout Analyze(
        IReadOnlyList<ArchiveEntry> entries,
        Func<ArchiveEntry, IReadOnlyList<string>?>? readPakAssets = null,
        IReadOnlyDictionary<string, string>? selections = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var files = entries.Where(e => !e.IsDirectory)
            .Select(e => (Entry: e, Path: Normalize(e.FullName)))
            .Where(f => f.Path.Length > 0 && !IsJunk(f.Path))
            .ToList();
        if (files.Count == 0)
            return UnrealInstallLayout.Unknown("Archive is empty");

        if (files.FirstOrDefault(f => InjectorTools.Contains(FileName(f.Path))) is { Entry: not null } tool)
        {
            return UnrealInstallLayout.Refused(
                $"This is a program you run yourself while the game is running ({FileName(tool.Path)} injects itself), " +
                "not a mod Modular can install. Extract it anywhere and start it from there.");
        }

        var layout = new UnrealInstallLayout();
        var routed = new HashSet<string>(StringComparer.Ordinal);
        void Route(ArchiveEntry entry, string destination, string type)
        {
            layout.FileRoutes[entry.FullName] = FileRoute.Heuristic(destination, type);
            routed.Add(entry.FullName);
        }

        // UE4SS itself: everything beside the folder holding UE4SS.dll goes to Win64.
        var ue4ss = files.FirstOrDefault(f => string.Equals(FileName(f.Path), "UE4SS.dll", StringComparison.OrdinalIgnoreCase));
        if (ue4ss.Entry is not null)
        {
            var dir = DirectoryOf(ue4ss.Path);
            var baseDir = string.Equals(FileName(dir), "ue4ss", StringComparison.OrdinalIgnoreCase) ? DirectoryOf(dir) : dir;
            foreach (var (entry, path) in files.Where(f => IsUnder(f.Path, baseDir)))
            {
                var relative = Relative(path, baseDir);
                if (!relative.Contains('/') && DocumentExtensions.Contains(Path.GetExtension(relative)))
                    continue;
                Route(entry, Win64 + relative, PackageTypes.UeUe4ss);
            }
            layout.IsUe4ss = true;
        }

        // Paths already laid out from the project folder keep their place (paks are placed below).
        foreach (var (entry, path) in files.Where(f => !routed.Contains(f.Entry.FullName) && !IsPak(f.Path)))
        {
            var at = IndexOfSegment(path, ProjectFolder);
            if (at >= 0)
                Route(entry, path[at..], PackageTypes.UeHook);
        }

        // Paks, with variant detection.
        var paks = files.Where(f => !routed.Contains(f.Entry.FullName) && IsPak(f.Path)).ToList();
        var losing = FindVariants(paks, readPakAssets, selections, layout);
        foreach (var (entry, path) in paks)
        {
            if (losing.Contains(path))
                continue;
            var logic = IndexOfSegment(path, "LogicMods") >= 0;
            var destination = (logic ? LogicMods : ModsPaks) + FileName(path);
            Route(entry, destination, logic ? PackageTypes.UeLogicMod : PackageTypes.UePak);
            foreach (var companion in PakCompanions)
            {
                var sibling = Path.ChangeExtension(path, companion);
                var match = files.FirstOrDefault(f => string.Equals(f.Path, sibling, StringComparison.OrdinalIgnoreCase));
                if (match.Entry is not null)
                    Route(match.Entry, Path.ChangeExtension(destination, companion), logic ? PackageTypes.UeLogicMod : PackageTypes.UePak);
            }
            if (logic)
                layout.LogicMods.Add(FileName(path));
            else
                layout.Paks.Add(FileName(path));
        }

        // UE4SS mods: a folder holding Scripts/main.lua or dlls/main.dll.
        var modRoots = files
            .Where(f => !routed.Contains(f.Entry.FullName))
            .Select(f => f.Path)
            .Where(p => p.EndsWith("/Scripts/main.lua", StringComparison.OrdinalIgnoreCase) ||
                        p.EndsWith("/dlls/main.dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => DirectoryOf(DirectoryOf(p)))
            .Where(d => d.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var root in modRoots)
        {
            var name = FileName(root);
            foreach (var (entry, path) in files.Where(f => !routed.Contains(f.Entry.FullName) && IsUnder(f.Path, root)))
                Route(entry, Ue4ssMods + name + "/" + Relative(path, root), PackageTypes.UeUe4ssMod);
            layout.Ue4ssMods.Add(name);
        }

        // 3DMigoto: the folder holding d3dx.ini, the 64-bit one when the archive has both.
        var migotoIni = files
            .Where(f => !routed.Contains(f.Entry.FullName) && string.Equals(FileName(f.Path), "d3dx.ini", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.Path.Contains("x64", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
        if (migotoIni.Entry is not null)
        {
            var dir = DirectoryOf(migotoIni.Path);
            foreach (var (entry, path) in files.Where(f => !routed.Contains(f.Entry.FullName) && IsUnder(f.Path, dir)))
                Route(entry, Win64 + Relative(path, dir), PackageTypes.UeMigoto);
            layout.IsMigoto = true;
        }

        // 3DMigoto shader folders, and proxy DLLs, at the top or in one wrapper folder. A
        // 32-bit build's files (x32/, x86/) never belong in a 64-bit game.
        foreach (var (entry, path) in files.Where(f => !routed.Contains(f.Entry.FullName)))
        {
            if (IndexOfSegment(path, "x32") >= 0 || IndexOfSegment(path, "x86") >= 0)
                continue;
            var segments = path.Split('/');
            for (var i = 0; i < Math.Min(2, segments.Length); i++)
            {
                if (i < segments.Length - 1 && segments[i] is var folder &&
                    (folder.Equals("ShaderFixes", StringComparison.OrdinalIgnoreCase) || folder.Equals("ShaderCache", StringComparison.OrdinalIgnoreCase)))
                {
                    Route(entry, Win64 + string.Join('/', segments.Skip(i)), PackageTypes.UeMigoto);
                    break;
                }
                if (i == segments.Length - 1 && ProxyDlls.Contains(segments[i]))
                {
                    Route(entry, Win64 + segments[i], PackageTypes.UeHook);
                    break;
                }
            }
        }

        foreach (var (entry, path) in files.Where(f => !routed.Contains(f.Entry.FullName)))
            layout.SkippedFiles.Add(path);

        if (layout.FileRoutes.Count == 0)
        {
            return UnrealInstallLayout.Refused(
                "Modular can't tell where these files go: there's no .pak, UE4SS mod (Scripts/main.lua), UE4SS, " +
                $"3DMigoto or {ProjectFolder}/ folder in the archive.");
        }

        layout.Confidence = 0.9;
        layout.Reason = Describe(layout);
        return layout;
    }

    /// <summary>
    /// Paks in the archive that list the same assets are versions of one mod. Offers a choice
    /// per such group and returns the paths of the paks not chosen.
    /// </summary>
    private static HashSet<string> FindVariants(
        List<(ArchiveEntry Entry, string Path)> paks,
        Func<ArchiveEntry, IReadOnlyList<string>?>? readPakAssets,
        IReadOnlyDictionary<string, string>? selections,
        UnrealInstallLayout layout)
    {
        var losing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (paks.Count < 2 || readPakAssets is null)
            return losing;

        var assets = paks.Select(p => (p.Path, Assets: readPakAssets(p.Entry)?.ToHashSet(StringComparer.OrdinalIgnoreCase)))
            .Where(p => p.Assets is { Count: > 0 })
            .ToList();

        // Connected groups of paks that share an asset.
        var groupOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var groups = new List<List<string>>();
        for (var i = 0; i < assets.Count; i++)
        {
            for (var j = i + 1; j < assets.Count; j++)
            {
                if (!assets[i].Assets!.Overlaps(assets[j].Assets!))
                    continue;
                var a = groupOf.GetValueOrDefault(assets[i].Path, -1);
                var b = groupOf.GetValueOrDefault(assets[j].Path, -1);
                if (a < 0 && b < 0)
                {
                    groups.Add([assets[i].Path, assets[j].Path]);
                    groupOf[assets[i].Path] = groupOf[assets[j].Path] = groups.Count - 1;
                }
                else if (a >= 0 && b < 0)
                {
                    groups[a].Add(assets[j].Path);
                    groupOf[assets[j].Path] = a;
                }
                else if (b >= 0 && a < 0)
                {
                    groups[b].Add(assets[i].Path);
                    groupOf[assets[i].Path] = b;
                }
                else if (a != b)
                {
                    foreach (var path in groups[b])
                        groupOf[path] = a;
                    groups[a].AddRange(groups[b]);
                    groups[b] = [];
                }
            }
        }

        foreach (var group in groups.Where(g => g.Count > 1))
        {
            var options = group.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            var id = FileName(options[0]);
            var choice = new InstallChoice
            {
                Id = id,
                Title = "These paks replace the same game files, so only one can be used. Which one?",
                Options = options.Select(p => new InstallChoiceOption { Id = FileName(p), Label = Path.GetFileNameWithoutExtension(p), FileCount = 1 }).ToList(),
            };
            var given = selections is not null && selections.TryGetValue(id, out var answer)
                ? choice.Options.FirstOrDefault(o => string.Equals(o.Id, answer, StringComparison.OrdinalIgnoreCase))?.Id
                : null;
            choice.IsResolved = given is not null;
            choice.SelectedOptionId = given ?? choice.Options[0].Id;
            layout.Choices.Add(choice);
            foreach (var path in options.Where(p => !string.Equals(FileName(p), choice.SelectedOptionId, StringComparison.OrdinalIgnoreCase)))
                losing.Add(path);
        }
        return losing;
    }

    private static string Describe(UnrealInstallLayout layout)
    {
        var parts = new List<string>();
        if (layout.IsUe4ss)
            parts.Add("UE4SS");
        if (layout.IsMigoto)
            parts.Add("3DMigoto");
        if (layout.Paks.Count > 0)
            parts.Add($"{layout.Paks.Count} pak(s) into ~mods: {string.Join(", ", layout.Paks)}");
        if (layout.LogicMods.Count > 0)
            parts.Add($"{layout.LogicMods.Count} Blueprint mod(s) into LogicMods");
        if (layout.Ue4ssMods.Count > 0)
            parts.Add($"UE4SS mod(s): {string.Join(", ", layout.Ue4ssMods)}");
        var other = layout.FileRoutes.Values.Count(r => r.PackageType is PackageTypes.UeHook or PackageTypes.UeMigoto);
        if (other > 0 && !layout.IsMigoto)
            parts.Add($"{other} file(s) beside the game executable");
        return "Unreal mod: " + string.Join("; ", parts);
    }

    private static bool IsPak(string path) => path.EndsWith(".pak", StringComparison.OrdinalIgnoreCase);

    private static int IndexOfSegment(string path, string segment)
    {
        var at = 0;
        foreach (var s in path.Split('/'))
        {
            if (string.Equals(s, segment, StringComparison.OrdinalIgnoreCase))
                return at;
            at += s.Length + 1;
        }
        return -1;
    }

    private static bool IsUnder(string path, string dir) =>
        dir.Length == 0 || path.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase);

    private static string Relative(string path, string dir) => dir.Length == 0 ? path : path[(dir.Length + 1)..];

    private static bool IsJunk(string path)
    {
        var name = FileName(path);
        return path.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) ||
               name is ".DS_Store" or "Thumbs.db" or "desktop.ini";
    }

    private static string Normalize(string path) => path.Replace('\\', '/').Trim('/');

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string DirectoryOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }
}

/// <summary>Where an Unreal mod archive's files go; see <see cref="UnrealArchiveAnalyzer"/>.</summary>
public sealed class UnrealInstallLayout
{
    public bool CanHandle => Refusal is null && FileRoutes.Count > 0;

    /// <summary>Why a recognisable archive can't be installed; the installer still claims it so the install stops with this.</summary>
    public string? Refusal { get; private init; }

    public double Confidence { get; set; }

    public string Reason { get; set; } = string.Empty;

    public bool IsUe4ss { get; set; }

    public bool IsMigoto { get; set; }

    public List<string> Paks { get; } = new();

    public List<string> LogicMods { get; } = new();

    public List<string> Ue4ssMods { get; } = new();

    public List<string> SkippedFiles { get; } = new();

    /// <summary>Versions to pick between, when paks in the archive replace the same assets.</summary>
    public List<InstallChoice> Choices { get; } = new();

    public Dictionary<string, FileRoute> FileRoutes { get; } = new(StringComparer.Ordinal);

    public static UnrealInstallLayout Unknown(string reason) => new() { Reason = reason };

    public static UnrealInstallLayout Refused(string reason) => new() { Reason = reason, Refusal = reason, Confidence = 0.5 };
}
