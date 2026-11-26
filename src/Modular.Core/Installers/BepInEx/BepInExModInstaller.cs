using Microsoft.Extensions.Logging;
using Modular.Core.Archives;
using Modular.Sdk.Archives;
using Modular.Sdk.Installers;

namespace Modular.Core.Installers.BepInEx;

/// <summary>
/// Installs mods for one BepInEx (Unity) game: BepInEx itself, plugins, game data and
/// 3DMigoto mods. See <see cref="BepInExArchiveAnalyzer"/>.
/// </summary>
/// <remarks>
/// Priority 91, above the generic BepInEx installer (80), which keeps an archive's wrapper
/// folders and readmes. An archive it recognises but can't place (a program) is still
/// claimed, so the install stops with the reason.
/// </remarks>
public sealed class BepInExModInstaller : IModInstaller
{
    private readonly BepInExArchiveAnalyzer _analyzer;
    private readonly IArchiveReaderFactory _archiveReaderFactory;
    private readonly ILogger<BepInExModInstaller>? _logger;

    /// <param name="installerId">Unique id, such as <c>vrising</c>.</param>
    /// <param name="gameName">Shown in the installer's name.</param>
    /// <param name="dataFolder">The game's <c>&lt;Name&gt;_Data</c> folder.</param>
    /// <param name="gameIds">The game ids it serves.</param>
    public BepInExModInstaller(string installerId, string gameName, string dataFolder, IReadOnlyList<string> gameIds,
        IArchiveReaderFactory? archiveReaderFactory = null, ILogger<BepInExModInstaller>? logger = null)
    {
        InstallerId = installerId;
        DisplayName = $"{gameName} Installer";
        SupportedGameIds = gameIds;
        _analyzer = new BepInExArchiveAnalyzer(dataFolder);
        _archiveReaderFactory = archiveReaderFactory ?? new ArchiveReaderFactory();
        _logger = logger;
    }

    public string InstallerId { get; }

    public string DisplayName { get; }

    public int Priority => 91;

    public IReadOnlyList<string> SupportedGameIds { get; }

    public Task<InstallDetectionResult> DetectAsync(string archivePath, CancellationToken ct = default)
    {
        try
        {
            using var reader = _archiveReaderFactory.Open(archivePath);
            if (reader == null)
                return Task.FromResult(new InstallDetectionResult { CanHandle = false, Reason = "Unable to open archive" });
            var layout = _analyzer.Analyze(reader.Entries);
            var claims = layout.CanHandle || layout.Refusal is not null;
            return Task.FromResult(new InstallDetectionResult
            {
                CanHandle = claims,
                Confidence = claims ? layout.Confidence : 0,
                InstallerType = layout.IsBepInEx ? "bepinex-pack" : "bepinex-mod",
                Reason = layout.Reason
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogError(ex, "BepInEx detection failed for {Path}", archivePath);
            return Task.FromResult(new InstallDetectionResult { CanHandle = false, Reason = $"Error: {ex.Message}" });
        }
    }

    public Task<InstallPlan> AnalyzeAsync(string archivePath, InstallContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var reader = _archiveReaderFactory.Open(archivePath)
            ?? throw new InvalidOperationException($"Unable to open archive: {archivePath}");
        var layout = _analyzer.Analyze(reader.Entries);
        if (!layout.CanHandle)
            throw new InvalidOperationException(layout.Refusal ?? layout.Reason);

        var plan = new InstallPlan
        {
            InstallerId = InstallerId,
            SourcePath = archivePath,
            TargetDirectory = context.GameDirectory,
            RootDirectories = context.ModPaths?.Roots,
            Operations = new List<FileOperation>(),
            Options = new Dictionary<string, object> { ["bepinex_pack"] = layout.IsBepInEx }
        };
        if (layout.SkippedFiles.Count > 0)
            plan.Options["bepinex_skipped"] = string.Join(", ", layout.SkippedFiles);

        foreach (var entry in reader.Entries.Where(e => !e.IsDirectory))
        {
            if (!layout.FileRoutes.TryGetValue(entry.FullName, out var route))
                continue;
            plan.Operations.Add(new FileOperation
            {
                Type = FileOperationType.Extract,
                SourcePath = entry.FullName,
                DestinationPath = route.Destination,
                SizeBytes = entry.Length,
                IsCritical = route.Destination.EndsWith(".dll", StringComparison.OrdinalIgnoreCase),
                TargetRoot = route.Root,
                PackageType = route.PackageType,
                RouteSource = route.RouteSource
            });
            plan.TotalBytes += entry.Length;
        }

        _logger?.LogInformation("BepInEx install plan: {Count} files — {Reason}", plan.Operations.Count, layout.Reason);
        return Task.FromResult(plan);
    }

    public Task<InstallResult> InstallAsync(InstallPlan plan, IProgress<InstallProgress>? progress = null, CancellationToken ct = default) =>
        ArchivePlanExecutor.ExecuteAsync(
            _archiveReaderFactory, plan, InstallerId,
            plan.Options?.TryGetValue("bepinex_pack", out var pack) == true && pack is true ? "Installing BepInEx" : "Installing mod",
            _logger, progress, ct);
}
