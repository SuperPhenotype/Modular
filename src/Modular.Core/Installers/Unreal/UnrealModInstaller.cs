using Microsoft.Extensions.Logging;
using Modular.Core.Archives;
using Modular.Sdk.Archives;
using Modular.Sdk.Installers;

namespace Modular.Core.Installers.Unreal;

/// <summary>
/// Installs mods for one Unreal Engine 4 game: paks, UE4SS and its mods, 3DMigoto. See
/// <see cref="UnrealArchiveAnalyzer"/>.
/// </summary>
/// <remarks>
/// Priority 91, like the other game-specific installers: above the generic pak and
/// loose-file installers. An archive it recognises but can't place (an injector tool) is
/// still claimed, so the install stops with the reason.
/// </remarks>
public sealed class UnrealModInstaller : IModInstaller
{
    /// <summary>Largest pak copied out to read its index when looking for versions of one mod.</summary>
    private const long MaxPakToInspect = 2L * 1024 * 1024 * 1024;

    private readonly UnrealArchiveAnalyzer _analyzer;
    private readonly IArchiveReaderFactory _archiveReaderFactory;
    private readonly ILogger<UnrealModInstaller>? _logger;

    /// <param name="installerId">Unique id, such as <c>scarsabove</c>.</param>
    /// <param name="gameName">Shown in progress messages.</param>
    /// <param name="projectFolder">The game's Unreal project folder, such as <c>ScarsAbove</c>.</param>
    /// <param name="gameIds">The game ids it serves.</param>
    public UnrealModInstaller(string installerId, string gameName, string projectFolder, IReadOnlyList<string> gameIds,
        IArchiveReaderFactory? archiveReaderFactory = null, ILogger<UnrealModInstaller>? logger = null)
    {
        InstallerId = installerId;
        DisplayName = $"{gameName} Installer";
        SupportedGameIds = gameIds;
        _analyzer = new UnrealArchiveAnalyzer(projectFolder);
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

            // Versions are only worked out when planning, which may need the paks read.
            var layout = _analyzer.Analyze(reader.Entries);
            var claims = layout.CanHandle || layout.Refusal is not null;
            return Task.FromResult(new InstallDetectionResult
            {
                CanHandle = claims,
                Confidence = claims ? layout.Confidence : 0,
                InstallerType = layout.IsUe4ss ? "unreal-ue4ss" : "unreal-mod",
                Reason = layout.Reason
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogError(ex, "Unreal detection failed for {Path}", archivePath);
            return Task.FromResult(new InstallDetectionResult { CanHandle = false, Reason = $"Error: {ex.Message}" });
        }
    }

    public Task<InstallPlan> AnalyzeAsync(string archivePath, InstallContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        using var reader = _archiveReaderFactory.Open(archivePath)
            ?? throw new InvalidOperationException($"Unable to open archive: {archivePath}");

        var layout = _analyzer.Analyze(reader.Entries, entry => ReadPakAssets(reader, entry), context.Selections);
        if (!layout.CanHandle)
            throw new InvalidOperationException(layout.Refusal ?? layout.Reason);

        var plan = new InstallPlan
        {
            InstallerId = InstallerId,
            SourcePath = archivePath,
            TargetDirectory = context.GameDirectory,
            RootDirectories = context.ModPaths?.Roots,
            Choices = layout.Choices,
            RequiresUserInput = layout.Choices.Any(c => !c.IsResolved),
            Operations = new List<FileOperation>(),
            Options = new Dictionary<string, object> { ["unreal_ue4ss"] = layout.IsUe4ss }
        };
        if (layout.SkippedFiles.Count > 0)
        {
            plan.Options["unreal_skipped"] = string.Join(", ", layout.SkippedFiles);
            _logger?.LogInformation("Not installed (readmes, pictures): {Files}", plan.Options["unreal_skipped"]);
        }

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
                IsCritical = route.PackageType is PackageTypes.UePak or PackageTypes.UeUe4ss,
                TargetRoot = route.Root,
                PackageType = route.PackageType,
                RouteSource = route.RouteSource
            });
            plan.TotalBytes += entry.Length;
        }

        _logger?.LogInformation("Unreal install plan: {Count} files — {Reason}", plan.Operations.Count, layout.Reason);
        return Task.FromResult(plan);
    }

    public Task<InstallResult> InstallAsync(InstallPlan plan, IProgress<InstallProgress>? progress = null, CancellationToken ct = default) =>
        ArchivePlanExecutor.ExecuteAsync(
            _archiveReaderFactory, plan, InstallerId,
            plan.Options?.TryGetValue("unreal_ue4ss", out var ue4ss) == true && ue4ss is true ? "Installing UE4SS" : "Installing mod",
            _logger, progress, ct);

    /// <summary>A pak entry's assets: copied to a temporary file, since its index sits at the end.</summary>
    private IReadOnlyList<string>? ReadPakAssets(IArchiveReader reader, ArchiveEntry entry)
    {
        if (entry.Length > MaxPakToInspect)
            return null;
        var temporary = Path.Combine(Path.GetTempPath(), $"modular-pak-{Guid.NewGuid():N}.pak");
        try
        {
            using (var source = reader.OpenEntryStream(entry))
            using (var target = File.Create(temporary))
                source.CopyTo(target);
            return UnrealPakIndex.Read(temporary);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
        {
            _logger?.LogWarning(ex, "Couldn't read {Pak} to compare it with the archive's other paks", entry.FullName);
            return null;
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
