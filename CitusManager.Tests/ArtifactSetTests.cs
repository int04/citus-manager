using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using CitusManager.Domain;
using CitusManager.Security;
using CitusManager.Services;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.BackupStorage;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace CitusManager.Tests;

public sealed class ArtifactSetTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"citus-artifact-set-{Guid.NewGuid():N}");

    [Fact]
    public async Task Streaming_single_artifact_uses_file_spool_and_commits_golden_bytes()
    {
        var spool = Path.Combine(_root, "spool");
        var runRoot = Path.Combine(spool, "run-1");
        var destinationRoot = Path.Combine(_root, "destination");
        const int length = 20 * 1024 * 1024 + 37;
        var producer = new StreamingFileArtifactProducer(
            spool, runRoot, "logical/database.dump",
            _ => new ValueTask<Stream>(new PatternStream(length)), length);
        var destination = new LocalBackupStorageProvider(new(destinationRoot));

        var result = await new ArtifactCommitter().CommitAsync(new(
            producer,
            [new("primary", destination, ArtifactDestinationRequirement.RequiredCandidate)]),
            CancellationToken.None);

        Assert.True(result.RequiredDestinationsSatisfied);
        Assert.Equal(length, new FileInfo(Path.Combine(destinationRoot, "logical", "database.dump")).Length);
        await using var expected = new PatternStream(length);
        var expectedHash = await HashAsync(expected);
        await using var actual = await destination.OpenReadAsync("logical/database.dump", CancellationToken.None);
        Assert.Equal(expectedHash, await HashAsync(actual));
        Assert.False(Directory.Exists(runRoot));
    }

    [Fact]
    public async Task Directory_producer_is_deterministic_and_records_per_file_checksums()
    {
        var runRoot = Path.Combine(_root, "directory");
        Directory.CreateDirectory(Path.Combine(runRoot, "nested"));
        await File.WriteAllBytesAsync(Path.Combine(runRoot, "z.bin"), [3, 4]);
        await File.WriteAllBytesAsync(Path.Combine(runRoot, "nested", "a.bin"), [1, 2]);

        var artifacts = await CollectAsync(new DirectoryBackupArtifactProducer(runRoot));

        Assert.Equal(["nested/a.bin", "z.bin"], artifacts.Select(x => x.RelativePath));
        Assert.All(artifacts, artifact =>
        {
            Assert.Equal(64, artifact.PlainSha256.Length);
            Assert.Equal(artifact.PlainSha256, artifact.StoredSha256);
            Assert.Null(artifact.Encryption);
            Assert.True(artifact.RequiredForRestore);
        });
    }

    [Fact]
    public async Task Legacy_stream_adapter_preserves_v1_manifest_and_adds_plain_stored_encryption_metadata()
    {
        var spool = new LocalBackupStorageProvider(new(Path.Combine(_root, "legacy")));
        var writer = new BackupArtifactWriter(new BackupSecretProtector(
            DataProtectionProvider.Create($"ArtifactSetTests.{Guid.NewGuid():N}")));
        await using var source = new PatternStream(5 * 1024 * 1024 + 9);
        var written = await writer.WriteAsync(source, new("cluster/run", new()
        {
            Encrypt = true,
            StagingDirectory = Path.Combine(_root, "stage")
        }), spool, CancellationToken.None);

        var artifacts = await CollectAsync(new LegacyV1ArtifactSetProducer(written, spool));

        var storedObject = Assert.Single(artifacts, x => x.Kind == BackupArtifactKind.LogicalArchive);
        Assert.NotNull(storedObject.Encryption);
        Assert.Equal("AES-256-GCM-framed", storedObject.Encryption!.Algorithm);
        Assert.Equal(written.Manifest.Objects[0].Sha256, storedObject.StoredSha256);
        Assert.Equal(written.ObjectPlaintextSha256[written.Manifest.Objects[0].Key], storedObject.PlainSha256);
        Assert.NotEqual(storedObject.PlainSha256, storedObject.StoredSha256);
        Assert.True(artifacts.Single(x => x.Kind == BackupArtifactKind.ClusterManifest).CommitLast);
    }

    [Fact]
    public async Task Legacy_copy_progress_excludes_manifest_and_counts_verified_skips_on_resume()
    {
        var spool = new LocalBackupStorageProvider(new(Path.Combine(_root, "legacy-progress")));
        var writer = new BackupArtifactWriter(new BackupSecretProtector(
            DataProtectionProvider.Create($"ArtifactSetProgress.{Guid.NewGuid():N}")));
        await using var source = new PatternStream(9 * 1024 * 1024 + 7);
        var written = await writer.WriteAsync(source, new("cluster/progress", new()
        {
            Encrypt = true,
            FrameSizeBytes = 4 * 1024 * 1024,
            ObjectSizeBytes = 4 * 1024 * 1024,
            StagingDirectory = Path.Combine(_root, "progress-stage")
        }), spool, CancellationToken.None);
        var storage = new FakeStorage();
        var committer = new ArtifactCommitter();

        var first = await committer.CommitAsync(new(
            new LegacyV1ArtifactSetProducer(written, spool),
            [new("primary", storage, ArtifactDestinationRequirement.RequiredCandidate)]), CancellationToken.None);
        var firstProgress = LegacyArtifactCopyProgressCalculator.Calculate(
            written.Manifest.Objects,
            first.Destinations[0].Artifacts.Where(x => x.Succeeded).Select(x => x.RelativePath));

        Assert.Equal(written.Manifest.Objects.Count, firstProgress.UploadedObjects);
        Assert.Equal(written.Manifest.Objects.Sum(x => x.StoredLength), firstProgress.UploadedBytes);
        Assert.Equal(written.Manifest.Objects.Count + 1, first.Destinations[0].UploadedArtifacts);

        var resumed = await committer.CommitAsync(new(
            new LegacyV1ArtifactSetProducer(written, spool),
            [new("primary", storage, ArtifactDestinationRequirement.RequiredCandidate,
                first.Destinations[0].ResumeStateJson)]), CancellationToken.None);
        var resumedProgress = LegacyArtifactCopyProgressCalculator.Calculate(
            written.Manifest.Objects,
            resumed.Destinations[0].Artifacts.Where(x => x.Succeeded).Select(x => x.RelativePath));

        Assert.True(resumed.RequiredDestinationsSatisfied);
        Assert.Equal(0, resumed.Destinations[0].UploadedArtifacts);
        Assert.All(resumed.Destinations[0].Artifacts, x => Assert.True(x.SkippedAfterVerification));
        Assert.Equal(firstProgress, resumedProgress);
    }

    [Fact]
    public async Task Multi_file_committer_allows_optional_destination_failure()
    {
        var artifacts = new DescriptorBackupArtifactProducer([
            Artifact("a.bin", [1, 2], required: true),
            Artifact("report.json", [3], required: false)
        ]);
        var primary = new FakeStorage();
        var optional = new FakeStorage { FailAllWrites = true };

        var result = await new ArtifactCommitter().CommitAsync(new(
            artifacts,
            [
                new("primary", primary, ArtifactDestinationRequirement.RequiredCandidate),
                new("secondary", optional, ArtifactDestinationRequirement.Optional)
            ]), CancellationToken.None);

        Assert.True(result.RequiredDestinationsSatisfied);
        Assert.False(result.OptionalCopyHealthHealthy);
        Assert.True(result.Destinations.Single(x => x.DestinationId == "primary").RequiredArtifactsCommitted);
        Assert.False(result.Destinations.Single(x => x.DestinationId == "secondary").RequiredArtifactsCommitted);
    }

    [Fact]
    public async Task All_required_destination_candidates_fail_without_false_commit()
    {
        var producer = new DescriptorBackupArtifactProducer([Artifact("required.bin", [1], required: true)]);
        var result = await new ArtifactCommitter().CommitAsync(new(producer,
            [
                new("required-1", new FakeStorage { FailAllWrites = true }, ArtifactDestinationRequirement.RequiredCandidate),
                new("required-2", new FakeStorage { FailAllWrites = true }, ArtifactDestinationRequirement.RequiredCandidate)
            ]), CancellationToken.None);

        Assert.False(result.RequiredDestinationsSatisfied);
        Assert.Equal(0, result.RequiredCopiesCommitted);
        Assert.All(result.Destinations, x => Assert.False(x.RequiredArtifactsCommitted));
    }

    [Fact]
    public async Task Optional_artifact_failure_degrades_health_without_invalidating_required_artifacts()
    {
        var storage = new FakeStorage { FailPathOnce = "report.json" };
        var result = await new ArtifactCommitter().CommitAsync(new(
            new DescriptorBackupArtifactProducer([
                Artifact("archive.bin", [1], required: true),
                Artifact("report.json", [2], required: false)
            ]),
            [new("primary", storage, ArtifactDestinationRequirement.RequiredCandidate)]), CancellationToken.None);

        Assert.True(result.RequiredDestinationsSatisfied);
        Assert.False(result.OptionalCopyHealthHealthy);
        Assert.True(result.Destinations[0].RequiredArtifactsCommitted);
        Assert.False(result.Destinations[0].OptionalArtifactsHealthy);
    }

    [Fact]
    public async Task Resume_after_partial_destination_reverifies_then_skips_completed_file()
    {
        var storage = new FakeStorage { FailPathOnce = "b.bin" };
        var producer = new DescriptorBackupArtifactProducer([
            Artifact("a.bin", [1], required: true),
            Artifact("b.bin", [2], required: true)
        ]);
        var committer = new ArtifactCommitter();
        var first = await committer.CommitAsync(new(producer,
            [new("destination", storage, ArtifactDestinationRequirement.RequiredCandidate)]), CancellationToken.None);
        Assert.False(first.RequiredDestinationsSatisfied);

        var resume = first.Destinations[0].ResumeStateJson;
        var second = await committer.CommitAsync(new(producer,
            [new("destination", storage, ArtifactDestinationRequirement.RequiredCandidate, resume)]), CancellationToken.None);

        Assert.True(second.RequiredDestinationsSatisfied);
        Assert.Equal(1, storage.WriteCounts["a.bin"]);
        Assert.Equal(2, storage.WriteCounts["b.bin"]);
        Assert.True(second.Destinations[0].Artifacts.Single(x => x.RelativePath == "a.bin").SkippedAfterVerification);
        Assert.True(storage.OpenCounts["a.bin"] >= 2);
    }

    [Fact]
    public async Task Committer_respects_global_bounded_concurrency()
    {
        var tracker = new ConcurrencyTracker();
        var producer = new DescriptorBackupArtifactProducer(Enumerable.Range(0, 6)
            .Select(x => Artifact($"{x:D2}.bin", [(byte)x], required: true)));
        var destinations = Enumerable.Range(0, 4)
            .Select(x => new ArtifactCommitDestination($"d{x}", new FakeStorage(tracker),
                ArtifactDestinationRequirement.RequiredCandidate)).ToArray();

        var result = await new ArtifactCommitter().CommitAsync(new(producer, destinations,
            new ArtifactCommitOptions { MaxConcurrency = 2, MinimumRequiredDestinationCopies = 1 }), CancellationToken.None);

        Assert.True(result.RequiredDestinationsSatisfied);
        Assert.InRange(tracker.Maximum, 1, 2);
    }

    [Fact]
    public async Task Outbound_resume_state_limit_fails_closed_before_required_commit()
    {
        var progressCalled = false;
        var result = await new ArtifactCommitter().CommitAsync(new(
            new DescriptorBackupArtifactProducer([Artifact("required.bin", [1], required: true)]),
            [new("primary", new FakeStorage(), ArtifactDestinationRequirement.RequiredCandidate)],
            new ArtifactCommitOptions { MaxResumeStateBytes = 64 },
            (_, _) =>
            {
                progressCalled = true;
                return ValueTask.CompletedTask;
            }), CancellationToken.None);

        Assert.False(result.RequiredDestinationsSatisfied);
        Assert.False(result.Destinations[0].RequiredArtifactsCommitted);
        Assert.False(progressCalled);
        Assert.Contains("resume state exceeds", result.Destinations[0].SafeError, StringComparison.OrdinalIgnoreCase);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(result.Destinations[0].ResumeStateJson) <= 64);
    }

    [Fact]
    public async Task Streaming_cancellation_cleans_only_owned_run_root()
    {
        var spool = Path.Combine(_root, "cancel-spool");
        var runRoot = Path.Combine(spool, "owned-run");
        Directory.CreateDirectory(spool);
        var sibling = Path.Combine(spool, "keep.txt");
        await File.WriteAllTextAsync(sibling, "keep");
        var producer = new StreamingFileArtifactProducer(spool, runRoot, "data.bin",
            _ => new ValueTask<Stream>(new EndlessStream()), long.MaxValue);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in producer.ProduceAsync(cts.Token)) { }
        });

        Assert.False(Directory.Exists(runRoot));
        Assert.True(File.Exists(sibling));
    }

    [Fact]
    public async Task Streaming_producer_refuses_run_root_outside_configured_spool()
    {
        var spool = Path.Combine(_root, "bounded-spool");
        var outside = Path.Combine(_root, "outside");
        var producer = new StreamingFileArtifactProducer(spool, outside, "data.bin",
            _ => new ValueTask<Stream>(new MemoryStream([1])), 1);

        await Assert.ThrowsAsync<IOException>(async () =>
        {
            await foreach (var _ in producer.ProduceAsync(CancellationToken.None)) { }
        });
        Assert.False(Directory.Exists(outside));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a\\b")]
    [InlineData("C:/escape")]
    [InlineData("a//b")]
    public void Portable_artifact_paths_reject_storage_key_injection(string path)
    {
        Assert.Throws<ArgumentException>(() => ArtifactRelativePath.Validate(path));
    }

    private static ProducedArtifact Artifact(string path, byte[] bytes, bool required)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new(BackupArtifactKind.LogicalDirectoryFile, path, bytes.Length, bytes.Length, sha, sha,
            "application/octet-stream", required, null,
            _ => new ValueTask<Stream>(new MemoryStream(bytes, writable: false)));
    }

    private static async Task<List<ProducedArtifact>> CollectAsync(IBackupArtifactProducer producer)
    {
        var result = new List<ProducedArtifact>();
        await foreach (var artifact in producer.ProduceAsync(CancellationToken.None)) result.Add(artifact);
        return result;
    }

    private static async Task<string> HashAsync(Stream stream)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0) break;
            hash.AppendData(buffer.AsSpan(0, read));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FakeStorage(ConcurrencyTracker? tracker = null) : IBackupStorageProvider
    {
        private readonly ConcurrentDictionary<string, byte[]> _content = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, int> WriteCounts { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, int> OpenCounts { get; } = new(StringComparer.Ordinal);
        public bool FailAllWrites { get; init; }
        public string? FailPathOnce { get; init; }
        private int _failedOnce;
        public string ProviderType => "Fake";

        public async Task WriteAsync(string key, Stream content, long contentLength, string contentType, CancellationToken cancellationToken)
        {
            key = BackupStorageKey.Validate(key);
            WriteCounts.AddOrUpdate(key, 1, (_, count) => count + 1);
            if (FailAllWrites || string.Equals(FailPathOnce, key, StringComparison.Ordinal) &&
                Interlocked.Exchange(ref _failedOnce, 1) == 0)
                throw new IOException("Injected write failure.");
            using var lease = tracker?.Enter();
            if (tracker is not null) await Task.Delay(15, cancellationToken);
            await using var memory = new MemoryStream();
            await content.CopyToAsync(memory, cancellationToken);
            if (memory.Length != contentLength) throw new InvalidDataException("Length mismatch.");
            _content[key] = memory.ToArray();
        }

        public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken)
        {
            key = BackupStorageKey.Validate(key);
            OpenCounts.AddOrUpdate(key, 1, (_, count) => count + 1);
            return Task.FromResult<Stream>(new MemoryStream(_content[key], writable: false));
        }

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(_content.ContainsKey(BackupStorageKey.Validate(key)));
        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            _content.TryRemove(BackupStorageKey.Validate(key), out _);
            return Task.CompletedTask;
        }
        public Task TestConnectionAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ConcurrencyTracker
    {
        private int _current;
        private int _maximum;
        public int Maximum => Volatile.Read(ref _maximum);
        public IDisposable Enter()
        {
            var current = Interlocked.Increment(ref _current);
            int observed;
            while (current > (observed = Volatile.Read(ref _maximum)))
                if (Interlocked.CompareExchange(ref _maximum, current, observed) == observed) break;
            return new Exit(this);
        }
        private sealed class Exit(ConcurrencyTracker owner) : IDisposable
        {
            public void Dispose() => Interlocked.Decrement(ref owner._current);
        }
    }

    private sealed class PatternStream(long length) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = (int)Math.Min(buffer.Length, length - _position);
            for (var index = 0; index < count; index++) buffer.Span[index] = (byte)((_position + index) % 251);
            _position += count;
            return ValueTask.FromResult(count);
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class EndlessStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
