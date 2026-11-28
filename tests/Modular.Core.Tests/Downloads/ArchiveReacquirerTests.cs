using System.IO.Compression;
using FluentAssertions;
using Modular.Core.Archives;
using Modular.Core.Backends;
using Modular.Core.Dependencies.Conventions;
using Modular.Core.Downloads;
using Modular.Core.Installers;
using Modular.Sdk.Backends;
using Modular.Sdk.Backends.Common;
using IModBackend = Modular.Core.Backends.IModBackend;
using Xunit;

namespace Modular.Core.Tests.Downloads;

public sealed class ArchiveReacquirerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("reacquire-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class LinkBackend : IModBackend
    {
        public string? Asked { get; private set; }
        public string Id => BackendIds.NexusMods;
        public string DisplayName => Id;
        public BackendCapabilities Capabilities => BackendCapabilities.None;
        public IReadOnlyList<string> ValidateConfiguration() => [];
        public Task<List<BackendMod>> GetUserModsAsync(string? gameDomain = null, CancellationToken ct = default) => Task.FromResult(new List<BackendMod>());
        public Task<List<BackendModFile>> GetModFilesAsync(string modId, string? gameDomain = null, FileFilter? filter = null, CancellationToken ct = default) =>
            Task.FromResult(new List<BackendModFile>());
        public Task<string?> ResolveDownloadUrlAsync(string modId, string fileId, string? gameDomain = null, CancellationToken ct = default)
        {
            Asked = $"{gameDomain}/{modId}/{fileId}";
            return Task.FromResult<string?>("https://example.invalid/file.zip");
        }
        public Task<BackendMod?> GetModInfoAsync(string modId, string? gameDomain = null, CancellationToken ct = default) => Task.FromResult<BackendMod?>(null);
        public Task DownloadModsAsync(string outputDirectory, string? gameDomain = null, DownloadOptions? options = null,
            IProgress<DownloadProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>A zip, its download record, then released (deleted, record kept); returns its path and bytes.</summary>
    private (string Path, byte[] Bytes) ReleasedArchive(string? fileId = "777")
    {
        var path = Path.Combine(_dir, "mod.zip");
        using (var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("data/a.txt").Open()))
            writer.Write("hello");
        var bytes = File.ReadAllBytes(path);
        DependencyConventions.WriteDownloadRecord(path, new DeclaredSource(BackendIds.NexusMods, "42", "fallout4", fileId));
        ArchiveRelease.Release(path, new ArchiveReaderFactory());
        File.Exists(path).Should().BeFalse();
        return (path, bytes);
    }

    private static BackendRegistry Registry(IModBackend backend)
    {
        var registry = new BackendRegistry();
        registry.Register(backend);
        return registry;
    }

    [Fact]
    public async Task ReleasedArchive_IsDownloadedAgain_FromItsRecord()
    {
        var (path, bytes) = ReleasedArchive();
        var backend = new LinkBackend();
        var reacquirer = new ArchiveReacquirer(Registry(backend), (_, dest, _) => File.WriteAllBytesAsync(dest, bytes));

        var (got, problem) = await reacquirer.EnsureAsync(path);

        problem.Should().BeNull();
        got.Should().Be(path);
        File.ReadAllBytes(path).Should().Equal(bytes);
        backend.Asked.Should().Be("fallout4/42/777");
    }

    [Fact]
    public async Task ADifferentFileUnderTheSameId_IsRefused()
    {
        var (path, _) = ReleasedArchive();
        var reacquirer = new ArchiveReacquirer(Registry(new LinkBackend()), (_, dest, _) => File.WriteAllTextAsync(dest, "something else"));

        var (got, problem) = await reacquirer.EnsureAsync(path);

        got.Should().BeNull();
        problem.Should().Contain("different file");
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task ARecordWithoutAFileId_SaysSo()
    {
        var (path, _) = ReleasedArchive(fileId: null);
        ArchiveReacquirer.CanReacquire(path).Should().BeFalse();
        (await new ArchiveReacquirer(Registry(new LinkBackend())).EnsureAsync(path)).Problem.Should().Contain("doesn't say which file");
    }
}
