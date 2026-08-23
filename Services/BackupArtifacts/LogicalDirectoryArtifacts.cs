using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace CitusManager.Services.BackupArtifacts;

public sealed record LogicalDirectoryFileManifest(string Path, long SizeBytes, string Sha256);

public sealed record LogicalDirectoryArtifactManifest(
    int FormatVersion,
    string ArtifactMode,
    int DumpJobs,
    int RestoreJobs,
    long TotalBytes,
    IReadOnlyList<LogicalDirectoryFileManifest> Files);

public sealed class LogicalDirectoryArtifactProducer(
    string runRoot,
    string artifactPrefix,
    int dumpJobs,
    int restoreJobs,
    DirectoryArtifactProducerOptions? configured = null) : IBackupArtifactProducer
{
    public const string ManifestFileName = "directory.manifest.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _prepareLock = new(1, 1);
    private IReadOnlyList<ProducedArtifact>? _prepared;

    public async IAsyncEnumerable<ProducedArtifact> ProduceAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var prepared = await PrepareAsync(cancellationToken);
        foreach (var artifact in prepared)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return artifact;
            await Task.Yield();
        }
    }

    private async Task<IReadOnlyList<ProducedArtifact>> PrepareAsync(CancellationToken cancellationToken)
    {
        if (_prepared is not null) return _prepared;
        await _prepareLock.WaitAsync(cancellationToken);
        try
        {
            if (_prepared is not null) return _prepared;
            _prepared = await PrepareCoreAsync(cancellationToken);
            return _prepared;
        }
        finally { _prepareLock.Release(); }
    }

    private async Task<IReadOnlyList<ProducedArtifact>> PrepareCoreAsync(CancellationToken cancellationToken)
    {
        var prefix = ArtifactRelativePath.Validate(artifactPrefix);
        var files = new List<LogicalDirectoryFileManifest>();
        var artifacts = new List<ProducedArtifact>();
        await foreach (var item in new DirectoryBackupArtifactProducer(runRoot, configured)
                           .ProduceAsync(cancellationToken).WithCancellation(cancellationToken))
        {
            var path = ArtifactRelativePath.Validate(item.RelativePath);
            files.Add(new(path, item.StoredLength, item.StoredSha256));
            artifacts.Add(item with
            {
                RelativePath = ArtifactRelativePath.Validate($"{prefix}/directory/{path}")
            });
        }

        if (files.Count == 0) throw new InvalidDataException("PostgreSQL directory dump is empty.");
        var result = artifacts.OrderBy(x => x.RelativePath, StringComparer.Ordinal).ToList();

        var manifest = new LogicalDirectoryArtifactManifest(
            1, "ParallelDirectory", dumpJobs, restoreJobs, files.Sum(x => x.SizeBytes),
            files.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        result.Add(new(
            Domain.BackupArtifactKind.ClusterManifest,
            ArtifactRelativePath.Validate($"{prefix}/{ManifestFileName}"),
            bytes.Length,
            bytes.Length,
            sha256,
            sha256,
            "application/vnd.citus-manager.logical-directory-manifest+json",
            true,
            null,
            ct =>
            {
                ct.ThrowIfCancellationRequested();
                return new ValueTask<Stream>(new MemoryStream(bytes, writable: false));
            },
            CommitLast: true));
        return result;
    }
}
