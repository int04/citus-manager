using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using CitusManager.Domain;
using CitusManager.Services.BackupStorage;

namespace CitusManager.Services.BackupArtifacts;

public sealed class CompositeBackupArtifactProducer(params IBackupArtifactProducer[] producers)
    : IBackupArtifactProducer, IOwnedArtifactProducerCleanup
{
    public async IAsyncEnumerable<ProducedArtifact> ProduceAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var producer in producers)
            await foreach (var artifact in producer.ProduceAsync(cancellationToken).WithCancellation(cancellationToken))
                yield return artifact;
    }

    public async ValueTask CleanupAsync()
    {
        foreach (var cleanup in producers.OfType<IOwnedArtifactProducerCleanup>())
            await cleanup.CleanupAsync();
    }
}

public sealed class DescriptorBackupArtifactProducer(IEnumerable<ProducedArtifact> artifacts) : IBackupArtifactProducer
{
    private readonly IReadOnlyList<ProducedArtifact> _artifacts = artifacts?.ToArray()
        ?? throw new ArgumentNullException(nameof(artifacts));

    public async IAsyncEnumerable<ProducedArtifact> ProduceAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var artifact in _artifacts.OrderBy(x => x.CommitLast).ThenBy(x => x.RelativePath, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return artifact;
            await Task.Yield();
        }
    }
}

public sealed class LegacyV1ArtifactSetProducer(
    BackupArtifactWriteResult writeResult,
    IBackupStorageProvider spool,
    BackupArtifactKind dataKind = BackupArtifactKind.LogicalArchive) : IBackupArtifactProducer
{
    public async IAsyncEnumerable<ProducedArtifact> ProduceAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var encryption = writeResult.Manifest.Encrypted
            ? new ArtifactEncryptionMetadata(
                "AES-256-GCM-framed",
                FrameSizeBytes: writeResult.Manifest.FrameSizeBytes,
                MetadataReference: writeResult.ManifestKey)
            : null;

        foreach (var item in writeResult.Manifest.Objects.OrderBy(x => x.Index))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = ArtifactRelativePath.Validate(item.Key);
            if (!writeResult.ObjectPlaintextSha256.TryGetValue(item.Key, out var plainSha256))
                throw new BackupArtifactIntegrityException("Legacy artifact plaintext checksum metadata is missing.");
            yield return new(
                dataKind,
                path,
                item.PlaintextLength,
                item.StoredLength,
                plainSha256,
                item.Sha256,
                "application/vnd.citus-manager.backup-object",
                true,
                encryption,
                ct => new(spool.OpenReadAsync(path, ct)));
            await Task.Yield();
        }

        var manifestPath = ArtifactRelativePath.Validate(writeResult.ManifestKey);
        var metadata = await ArtifactHashing.HashStorageObjectAsync(spool, manifestPath, cancellationToken);
        yield return new(
            BackupArtifactKind.ClusterManifest,
            manifestPath,
            metadata.Length,
            metadata.Length,
            metadata.Sha256,
            metadata.Sha256,
            "application/vnd.citus-manager.backup-manifest+json",
            true,
            null,
            ct => new(spool.OpenReadAsync(manifestPath, ct)),
            CommitLast: true);
    }
}

public sealed record DirectoryArtifactProducerOptions
{
    public int MaxFiles { get; init; } = 100_000;
    public long MaxFileBytes { get; init; } = 1L << 40;
    public long MaxTotalBytes { get; init; } = 4L << 40;
    public BackupArtifactKind Kind { get; init; } = BackupArtifactKind.LogicalDirectoryFile;
    public bool RequiredForRestore { get; init; } = true;
    public string ContentType { get; init; } = "application/octet-stream";
}

public sealed class DirectoryBackupArtifactProducer(
    string runRoot,
    DirectoryArtifactProducerOptions? configured = null) : IBackupArtifactProducer
{
    private readonly DirectoryArtifactProducerOptions _options = configured ?? new();

    public async IAsyncEnumerable<ProducedArtifact> ProduceAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(runRoot);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Artifact run root does not exist.");
        ValidateOptions(_options);
        var files = EnumerateFilesWithoutLinks(root, _options.MaxFiles);
        long total = 0;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = ArtifactRelativePath.Validate(
                Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'));
            var safeFile = ArtifactFileSystemSafety.ResolveUnderRoot(root, relativePath, requireExistingFile: true);
            var metadata = await ArtifactHashing.HashFileAsync(safeFile, _options.MaxFileBytes, cancellationToken);
            total = checked(total + metadata.Length);
            if (total > _options.MaxTotalBytes) throw new IOException("Artifact directory exceeds configured total size limit.");
            yield return new(
                _options.Kind,
                relativePath,
                metadata.Length,
                metadata.Length,
                metadata.Sha256,
                metadata.Sha256,
                _options.ContentType,
                _options.RequiredForRestore,
                null,
                ct => new ValueTask<Stream>(OpenSafeFile(root, relativePath, ct)));
        }
    }

    private static IReadOnlyList<string> EnumerateFilesWithoutLinks(string root, int maxFiles)
    {
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Artifact directory contains a symbolic link or reparse point.");
                if (Directory.Exists(entry)) pending.Push(entry);
                else
                {
                    files.Add(entry);
                    if (files.Count > maxFiles) throw new IOException("Artifact directory file count limit exceeded.");
                }
            }
        }

        files.Sort(StringComparer.Ordinal);
        return files;
    }

    private static Stream OpenSafeFile(string root, string relativePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new FileStream(
            ArtifactFileSystemSafety.ResolveUnderRoot(root, relativePath, requireExistingFile: true),
            FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static void ValidateOptions(DirectoryArtifactProducerOptions options)
    {
        if (options.MaxFiles <= 0 || options.MaxFileBytes < 0 || options.MaxTotalBytes < 0 ||
            options.MaxFileBytes > options.MaxTotalBytes)
            throw new ArgumentOutOfRangeException(nameof(options), "Artifact directory limits are invalid.");
    }
}

public sealed class StreamingFileArtifactProducer(
    string configuredSpoolRoot,
    string runRoot,
    string relativePath,
    Func<CancellationToken, ValueTask<Stream>> openSourceAsync,
    long maxPlainBytes,
    BackupArtifactKind kind = BackupArtifactKind.LogicalArchive,
    bool requiredForRestore = true,
    string contentType = "application/octet-stream") : IBackupArtifactProducer, IOwnedArtifactProducerCleanup
{
    private int _cleaned;

    public async IAsyncEnumerable<ProducedArtifact> ProduceAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (maxPlainBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxPlainBytes));
        var path = ArtifactRelativePath.Validate(relativePath);
        var ownedRunRoot = ArtifactFileSystemSafety.ValidateOwnedRunRoot(configuredSpoolRoot, runRoot);
        Directory.CreateDirectory(ownedRunRoot);
        var target = ArtifactFileSystemSafety.ResolveUnderRoot(ownedRunRoot, path, requireExistingFile: false);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        long length = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using var source = await openSourceAsync(cancellationToken);
            await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (true)
                {
                    var read = await source.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    length = checked(length + read);
                    if (length > maxPlainBytes) throw new IOException("Streaming artifact exceeds configured size limit.");
                    hash.AppendData(buffer.AsSpan(0, read));
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                await output.FlushAsync(cancellationToken);
            }

            var sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
            yield return new(kind, path, length, length, sha256, sha256, contentType,
                requiredForRestore, null,
                ct => new ValueTask<Stream>(OpenGeneratedFile(ownedRunRoot, path, ct)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            if (cancellationToken.IsCancellationRequested)
                await CleanupAsync();
        }
    }

    public ValueTask CleanupAsync()
    {
        if (Interlocked.Exchange(ref _cleaned, 1) == 0)
            ArtifactFileSystemSafety.DeleteOwnedRunRoot(configuredSpoolRoot, runRoot);
        return ValueTask.CompletedTask;
    }

    private static Stream OpenGeneratedFile(string root, string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new FileStream(ArtifactFileSystemSafety.ResolveUnderRoot(root, path, true), FileMode.Open,
            FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }
}

internal static class ArtifactHashing
{
    internal sealed record Result(long Length, string Sha256);

    public static async Task<Result> HashStorageObjectAsync(
        IBackupStorageProvider storage, string key, CancellationToken cancellationToken)
    {
        await using var stream = await storage.OpenReadAsync(key, cancellationToken);
        return await HashStreamAsync(stream, long.MaxValue, cancellationToken);
    }

    public static async Task<Result> HashFileAsync(string path, long maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await HashStreamAsync(stream, maxBytes, cancellationToken);
    }

    public static async Task<Result> HashStreamAsync(Stream stream, long maxBytes, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
        long length = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0) break;
                length = checked(length + read);
                if (length > maxBytes) throw new IOException("Artifact exceeds declared or configured size limit.");
                hash.AppendData(buffer.AsSpan(0, read));
            }
            return new(length, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
