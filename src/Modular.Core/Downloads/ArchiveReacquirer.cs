using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Modular.Core.Backends;
using Modular.Core.Dependencies.Conventions;
using Modular.Core.Installers;

namespace Modular.Core.Downloads;

/// <summary>
/// Gets a released archive back from where it came from, so a mod is never tied to the one
/// installation it was first staged for. Installing it somewhere else, restoring a profile or
/// snapshot that needs it, or reinstalling it, all work from its record alone.
/// </summary>
/// <remarks>
/// A staged install deletes the archive and keeps <c>&lt;archive&gt;.modular.json</c>
/// (<see cref="ArchiveRelease"/>): the hub, mod and file it came from, and its SHA-256. This
/// downloads that file again to the archive's old path, and keeps it only if it is the same
/// file (a hub can replace a file's contents under the same id).
/// </remarks>
public sealed class ArchiveReacquirer
{
    private readonly BackendRegistry _backends;
    private readonly Func<Uri, string, CancellationToken, Task> _download;
    private readonly ILogger<ArchiveReacquirer>? _logger;

    /// <param name="download">Downloads a URL to a file; replaceable so tests need no network.</param>
    public ArchiveReacquirer(BackendRegistry backends, Func<Uri, string, CancellationToken, Task>? download = null,
        ILogger<ArchiveReacquirer>? logger = null)
    {
        _backends = backends;
        _download = download ?? HttpDownloadAsync;
        _logger = logger;
    }

    /// <summary>Whether a released archive's record names the file, so it can be downloaded again.</summary>
    public static bool CanReacquire(string archivePath) =>
        ArchiveRelease.IsReleased(archivePath) && DependencyConventions.ReadDownloadRecord(archivePath).Source is { FileId.Length: > 0 };

    /// <summary>
    /// Makes <paramref name="archivePath"/> exist again: returns it when it is there, downloads it
    /// when it was released and its record names the file, and otherwise says why it can't.
    /// </summary>
    public async Task<(string? Path, string? Problem)> EnsureAsync(string? archivePath, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(archivePath))
            return (null, "no archive is recorded for it");
        if (File.Exists(archivePath))
            return (archivePath, null);
        if (!ArchiveRelease.IsReleased(archivePath))
            return (null, $"its archive is gone ({archivePath})");

        var source = DependencyConventions.ReadDownloadRecord(archivePath).Source;
        if (source is not { FileId: { Length: > 0 } fileId })
            return (null, $"its archive was released and the record doesn't say which file it was; download {Path.GetFileName(archivePath)} again");
        if (_backends.Get(source.BackendId) is not { } backend)
            return (null, $"{source.BackendId} isn't set up, so {Path.GetFileName(archivePath)} can't be downloaded again");

        progress?.Report($"Downloading {Path.GetFileName(archivePath)} again from {source.BackendId}...");
        string? url;
        try
        {
            url = await backend.ResolveDownloadUrlAsync(source.ModId, fileId, source.GameDomain, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or ArgumentException)
        {
            return (null, $"{source.BackendId} wouldn't give a download link: {ex.Message}");
        }
        if (url is null)
            return (null, $"{source.BackendId} has no download for file {fileId} any more");

        var temporary = archivePath + ".modular-download";
        try
        {
            await _download(new Uri(url), temporary, ct);
            var expected = DependencyConventions.ReadReleased(archivePath)?.Sha256;
            if (expected is { Length: > 0 })
            {
                string actual;
                await using (var stream = File.OpenRead(temporary))
                    actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    return (null, $"{source.BackendId} now serves a different file under that id (SHA-256 {actual[..12]}…, recorded {expected[..Math.Min(12, expected.Length)]}…); " +
                                  "update the mod instead");
                }
            }
            File.Move(temporary, archivePath, overwrite: true);
            _logger?.LogInformation("Re-acquired {Archive} from {Backend} {Mod}/{File}", archivePath, source.BackendId, source.ModId, fileId);
            return (archivePath, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            return (null, $"downloading it again failed: {ex.Message}");
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static async Task HttpDownloadAsync(Uri uri, string destination, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Modular");
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var target = File.Create(destination);
        await response.Content.CopyToAsync(target, ct);
    }
}
