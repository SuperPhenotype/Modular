using Modular.Sdk.Archives;
using Modular.Sdk.Installers;

namespace Modular.Core.Installers.BepInEx;

/// <summary>
/// Works out where each file of a mod for a BepInEx (Unity) game goes, relative to the game
/// folder. <see cref="DataFolder"/> is the game's <c>&lt;Name&gt;_Data</c> folder.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A BepInEx pack (it has <c>BepInEx/core/</c>) goes to the game folder as laid out,
/// Thunderstore's <c>manifest.json</c>, icon and readme left out.</item>
/// <item>Paths that start at <c>BepInEx/</c> or the data folder keep their place.</item>
/// <item>A <c>plugins/</c>, <c>config/</c> or <c>patchers/</c> folder goes under <c>BepInEx/</c>.</item>
/// <item>3DMigoto (the folder holding <c>d3dx.ini</c>, 64-bit preferred), its <c>ShaderFixes/</c>
/// and its texture mods (a <c>Mods/</c> folder of <c>.ini</c> files) go to the game folder.</item>
/// <item>Any other DLL is a plugin: it and the files beside it go to <c>BepInEx/plugins/</c>.</item>
/// </list>
/// </remarks>
public sealed class BepInExArchiveAnalyzer(string dataFolder)
{
    public string DataFolder { get; } = dataFolder;

    private static readonly HashSet<string> BepInExFolders = new(StringComparer.OrdinalIgnoreCase) { "plugins", "config", "patchers" };

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".html", ".htm", ".pdf", ".rtf", ".url", ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp",
    };

    /// <summary>Package metadata from Thunderstore and Vortex, never game files.</summary>
    private static readonly HashSet<string> PackageFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "manifest.json", "icon.png", "LICENSE", "vortex_override_instructions.json",
    };

    public BepInExInstallLayout Analyze(IReadOnlyList<ArchiveEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var files = entries.Where(e => !e.IsDirectory)
            .Select(e => (Entry: e, Path: Normalize(e.FullName)))
            .Where(f => f.Path.Length > 0 && !IsJunk(f.Path))
            .ToList();
        if (files.Count == 0)
            return BepInExInstallLayout.Unknown("Archive is empty");

        var layout = new BepInExInstallLayout();
        var routed = new HashSet<string>(StringComparer.Ordinal);
        void Route(ArchiveEntry entry, string destination, string type)
        {
            layout.FileRoutes[entry.FullName] = FileRoute.Heuristic(destination, type);
            routed.Add(entry.FullName);
        }
        IEnumerable<(ArchiveEntry Entry, string Path)> Left() => files.Where(f => !routed.Contains(f.Entry.FullName));

        // A 32-bit build's files (3DMigoto's x32/) never belong in a 64-bit game.
        foreach (var (entry, path) in files.Where(f => IndexOfSegment(f.Path, "x32") >= 0 || IndexOfSegment(f.Path, "x86") >= 0))
        {
            routed.Add(entry.FullName);
            layout.SkippedFiles.Add(path);
        }

        // A BepInEx pack: everything beside its BepInEx/ folder goes to the game folder.
        var core = files.FirstOrDefault(f => IndexOfSegments(f.Path, "BepInEx", "core") >= 0);
        if (core.Entry is not null)
        {
            var baseDir = core.Path[..IndexOfSegments(core.Path, "BepInEx", "core")].TrimEnd('/');
            foreach (var (entry, path) in Left().Where(f => IsUnder(f.Path, baseDir)).ToList())
            {
                var relative = Relative(path, baseDir);
                if (!relative.Contains('/') && IsDocument(relative))
                    continue;
                Route(entry, relative, PackageTypes.BepInExCore);
            }
            layout.IsBepInEx = true;
        }

        // Laid out from the game folder already.
        foreach (var (entry, path) in Left().ToList())
        {
            var at = IndexOfSegment(path, "BepInEx");
            if (at < 0)
                at = IndexOfSegment(path, DataFolder);
            if (at >= 0)
                Route(entry, path[at..], PackageTypes.BepInExPlugin);
        }

        // plugins/, config/, patchers/ at the top or inside one wrapper folder.
        foreach (var (entry, path) in Left().ToList())
        {
            var segments = path.Split('/');
            for (var i = 0; i < Math.Min(2, segments.Length - 1); i++)
            {
                if (BepInExFolders.Contains(segments[i]))
                {
                    Route(entry, "BepInEx/" + segments[i].ToLowerInvariant() + "/" + string.Join('/', segments.Skip(i + 1)), PackageTypes.BepInExPlugin);
                    break;
                }
            }
        }

        // 3DMigoto: the folder holding d3dx.ini (64-bit when both are present).
        var migotoIni = Left()
            .Where(f => string.Equals(FileName(f.Path), "d3dx.ini", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
        if (migotoIni.Entry is not null)
        {
            var dir = DirectoryOf(migotoIni.Path);
            foreach (var (entry, path) in Left().Where(f => IsUnder(f.Path, dir)).ToList())
                Route(entry, Relative(path, dir), PackageTypes.UeMigoto);
            layout.IsMigoto = true;
        }

        // 3DMigoto texture mods (Mods/ holding .ini files) and shader fixes, at the top or in a wrapper.
        var migotoModsRoots = Left()
            .Select(f => (f.Path, At: SegmentIndexUpTo(f.Path, "Mods", 1)))
            .Where(f => f.At >= 0 && f.Path.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Path[..f.At])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var (entry, path) in Left().ToList())
        {
            var mods = migotoModsRoots.FirstOrDefault(r => path.StartsWith(r + "Mods/", StringComparison.OrdinalIgnoreCase));
            if (mods is not null)
            {
                Route(entry, path[mods.Length..], PackageTypes.UeMigoto);
                layout.MigotoMods = true;
                continue;
            }
            var fixes = SegmentIndexUpTo(path, "ShaderFixes", 1);
            if (fixes >= 0)
                Route(entry, path[fixes..], PackageTypes.UeMigoto);
        }

        // Any other DLL is a plugin; it and the files beside it go to BepInEx/plugins/.
        var dllDirs = Left().Where(f => f.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(f => DirectoryOf(f.Path)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(d => d.Length).ToList();
        if (dllDirs.Count > 0)
        {
            // The folder all the DLLs share, so plugins in sibling folders keep that layout.
            var pluginRoot = dllDirs.Aggregate(CommonDirectory);
            foreach (var (entry, path) in Left().Where(f => IsUnder(f.Path, pluginRoot)).ToList())
            {
                var relative = Relative(path, pluginRoot);
                if (IsDocument(FileName(relative)))
                    continue;
                Route(entry, "BepInEx/plugins/" + relative, PackageTypes.BepInExPlugin);
                if (relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    layout.Plugins.Add(FileName(relative));
            }
        }

        layout.Plugins.AddRange(layout.FileRoutes
            .Where(r => r.Value.Destination.StartsWith("BepInEx/plugins/", StringComparison.OrdinalIgnoreCase) &&
                        r.Value.Destination.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(r => FileName(r.Value.Destination))
            .Where(n => !layout.Plugins.Contains(n)));

        foreach (var (_, path) in Left())
            layout.SkippedFiles.Add(path);

        if (layout.FileRoutes.Count == 0)
        {
            var exe = files.FirstOrDefault(f => f.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            return BepInExInstallLayout.Refused(exe.Entry is not null
                ? $"This is a program you run yourself ({FileName(exe.Path)}), not a mod Modular can install."
                : $"Modular can't tell where these files go: there's no BepInEx plugin (.dll), BepInEx/, {DataFolder}/ or 3DMigoto mod in the archive.");
        }

        layout.Confidence = 0.9;
        layout.Reason = Describe(layout);
        return layout;
    }

    private static string Describe(BepInExInstallLayout layout)
    {
        var parts = new List<string>();
        if (layout.IsBepInEx)
            parts.Add("BepInEx");
        if (layout.Plugins.Count > 0)
            parts.Add($"plugin(s): {string.Join(", ", layout.Plugins.Distinct(StringComparer.OrdinalIgnoreCase))}");
        if (layout.IsMigoto)
            parts.Add("3DMigoto");
        if (layout.MigotoMods)
            parts.Add("3DMigoto texture mod");
        var data = layout.FileRoutes.Count(r => r.Value.Destination.Contains("_Data/", StringComparison.OrdinalIgnoreCase));
        if (data > 0)
            parts.Add($"{data} game data file(s)");
        return "BepInEx mod: " + string.Join("; ", parts);
    }

    private static bool IsDocument(string name) =>
        PackageFiles.Contains(name) || DocumentExtensions.Contains(Path.GetExtension(name)) ||
        name.StartsWith("README", StringComparison.OrdinalIgnoreCase) || name.StartsWith("CHANGELOG", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase);

    /// <summary>Character index of a segment within the first <paramref name="maxSegmentIndex"/>+1 segments, else -1.</summary>
    private static int SegmentIndexUpTo(string path, string segment, int maxSegmentIndex)
    {
        var segments = path.Split('/');
        var at = 0;
        for (var i = 0; i < segments.Length - 1 && i <= maxSegmentIndex; i++)
        {
            if (string.Equals(segments[i], segment, StringComparison.OrdinalIgnoreCase))
                return at;
            at += segments[i].Length + 1;
        }
        return -1;
    }

    private static int IndexOfSegment(string path, string segment) => SegmentIndexUpTo(path, segment, int.MaxValue);

    private static int IndexOfSegments(string path, string first, string second)
    {
        var at = 0;
        var segments = path.Split('/');
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (string.Equals(segments[i], first, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(segments[i + 1], second, StringComparison.OrdinalIgnoreCase))
            {
                return at;
            }
            at += segments[i].Length + 1;
        }
        return -1;
    }

    private static string CommonDirectory(string a, string b)
    {
        var x = a.Split('/');
        var y = b.Split('/');
        var n = 0;
        while (n < x.Length && n < y.Length && string.Equals(x[n], y[n], StringComparison.OrdinalIgnoreCase))
            n++;
        return a.Length == 0 || b.Length == 0 ? string.Empty : string.Join('/', x.Take(n));
    }

    private static bool IsUnder(string path, string dir) =>
        dir.Length == 0 || path.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase);

    private static string Relative(string path, string dir) => dir.Length == 0 ? path : path[(dir.Length + 1)..];

    private static bool IsJunk(string path)
    {
        var name = FileName(path);
        return path.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) || name is ".DS_Store" or "Thumbs.db" or "desktop.ini";
    }

    private static string Normalize(string path) => path.Replace('\\', '/').Trim('/');

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string DirectoryOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }
}

/// <summary>Where a BepInEx game's mod archive files go; see <see cref="BepInExArchiveAnalyzer"/>.</summary>
public sealed class BepInExInstallLayout
{
    public bool CanHandle => Refusal is null && FileRoutes.Count > 0;

    public string? Refusal { get; private init; }

    public double Confidence { get; set; }

    public string Reason { get; set; } = string.Empty;

    public bool IsBepInEx { get; set; }

    public bool IsMigoto { get; set; }

    public bool MigotoMods { get; set; }

    public List<string> Plugins { get; } = new();

    public List<string> SkippedFiles { get; } = new();

    public Dictionary<string, FileRoute> FileRoutes { get; } = new(StringComparer.Ordinal);

    public static BepInExInstallLayout Unknown(string reason) => new() { Reason = reason };

    public static BepInExInstallLayout Refused(string reason) => new() { Reason = reason, Refusal = reason, Confidence = 0.5 };
}
