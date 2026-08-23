using System.Text.Json;
using CitusManager.Domain;
using CitusManager.Services;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.BackupStorage;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace CitusManager.Tests;

public sealed class LogicalParallelBackupTests
{
    [Fact]
    public void Legacy_policy_snapshot_uses_safe_logical_defaults()
    {
        var json = """
            {"scheduleUnit":1,"scheduleInterval":1,"retryCount":3,"retentionMaxAgeDays":30,
             "retentionMinBackups":3,"retentionMaxBackups":30,"encryptionEnabled":true,
             "objectSizeBytes":268435456,"storages":[],"notifications":[]}
            """;

        var snapshot = JsonSerializer.Deserialize<BackupPolicySnapshot>(json,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.NotNull(snapshot);
        Assert.Equal(LogicalArtifactMode.CustomStream, snapshot.LogicalArtifactMode);
        Assert.Equal(1, snapshot.LogicalDumpJobs);
        Assert.Equal(4, snapshot.LogicalRestoreJobs);
        Assert.Equal(4, RestoreService.ReadRestoreJobs(json));
    }

    [Theory]
    [InlineData(100, 3, 90, 4)]
    [InlineData(20, 1, 10, 8)]
    public void Connection_capacity_accepts_jobs_plus_control_connection(
        int maxConnections, int reserved, int used, int jobs) =>
        LogicalBackupEngine.ValidateConnectionCapacity(maxConnections, reserved, used, jobs);

    [Fact]
    public void Connection_capacity_fails_closed_when_headroom_is_too_small()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            LogicalBackupEngine.ValidateConnectionCapacity(20, 3, 13, 4));
        Assert.Contains("needs 5", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Directory_spool_preflight_applies_safety_factor_and_fails_closed()
    {
        LogicalBackupEngine.ValidateSpoolCapacity(1_000, 1_250, 1.25);
        var error = Assert.Throws<IOException>(() =>
            LogicalBackupEngine.ValidateSpoolCapacity(1_000, 1_249, 1.25));
        Assert.Contains("requires 1250", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Directory_policy_with_encryption_is_rejected_before_persistence()
    {
        var request = new CitusManager.Contracts.SaveBackupPolicyRequest
        {
            LogicalArtifactMode = Contracts.LogicalArtifactMode.ParallelDirectory,
            LogicalDumpJobs = 4,
            LogicalRestoreJobs = 4,
            EncryptionEnabled = true
        };

        var error = Assert.Throws<ArgumentException>(() => BackupService.ValidateLogicalPolicy(request));
        Assert.Equal("EncryptionEnabled", error.ParamName);
        Assert.Contains("plaintext", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Directory_producer_is_deterministic_and_manifest_reconstructs_file_set()
    {
        var root = Path.Combine(Path.GetTempPath(), "citus-manager-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "nested"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "toc.dat"), "toc");
            await File.WriteAllTextAsync(Path.Combine(root, "nested", "2.dat"), "data");
            var producer = new LogicalDirectoryArtifactProducer(root, "clusters/a/backups/b", 4, 8);

            var artifacts = new List<ProducedArtifact>();
            await foreach (var artifact in producer.ProduceAsync(CancellationToken.None)) artifacts.Add(artifact);

            Assert.Equal([
                "clusters/a/backups/b/directory/nested/2.dat",
                "clusters/a/backups/b/directory/toc.dat",
                "clusters/a/backups/b/directory.manifest.json"
            ], artifacts.Select(x => x.RelativePath));
            Assert.True(artifacts[^1].CommitLast);
            await using var stream = await artifacts[^1].OpenStoredReadAsync(CancellationToken.None);
            var manifest = await JsonSerializer.DeserializeAsync<LogicalDirectoryArtifactManifest>(stream,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.NotNull(manifest);
            Assert.Equal(4, manifest.DumpJobs);
            Assert.Equal(8, manifest.RestoreJobs);
            Assert.Equal(["nested/2.dat", "toc.dat"], manifest.Files.Select(x => x.Path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Prepared_directory_manifest_is_immutable_and_source_mutation_fails_commit_verification()
    {
        var root = Path.Combine(Path.GetTempPath(), "citus-manager-tests", Guid.NewGuid().ToString("N"));
        var storageRoot = root + "-storage";
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "toc.dat");
            await File.WriteAllTextAsync(sourcePath, "original");
            var producer = new LogicalDirectoryArtifactProducer(root, "clusters/a/backups/race", 4, 4);
            var first = await MaterializeAsync(producer);
            var anchor = first.Single(x => x.CommitLast);
            await using var anchorStream = await anchor.OpenStoredReadAsync(CancellationToken.None);
            var anchorBytes = await ReadAllAsync(anchorStream);
            var anchorSha = Convert.ToHexStringLower(SHA256.HashData(anchorBytes));

            await File.WriteAllTextAsync(sourcePath, "mutated-after-prepare");
            var replay = await MaterializeAsync(producer);
            Assert.Equal(anchorSha, replay.Single(x => x.CommitLast).StoredSha256);

            var storage = new LocalBackupStorageProvider(new(storageRoot));
            var result = await new ArtifactCommitter().CommitAsync(new(
                producer,
                [new("required", storage, ArtifactDestinationRequirement.RequiredCandidate)],
                new ArtifactCommitOptions { MinimumRequiredDestinationCopies = 1 }), CancellationToken.None);

            Assert.False(result.RequiredDestinationsSatisfied);
            Assert.False(await storage.ExistsAsync("clusters/a/backups/race/directory.manifest.json", CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            if (Directory.Exists(storageRoot)) Directory.Delete(storageRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("{\"formatVersion\":1,\"formatVersion\":1}")]
    [InlineData("{\"formatVersion\":1} trailing")]
    public void Hostile_directory_manifest_json_is_rejected(string json)
    {
        var error = Assert.Throws<InvalidDataException>(() =>
            RestoreRunExecutor.ParseDirectoryManifestJson(Encoding.UTF8.GetBytes(json)));
        Assert.Contains("Directory artifact manifest JSON", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Directory_manifest_rejects_duplicate_paths_before_download()
    {
        var manifest = new LogicalDirectoryArtifactManifest(1, "ParallelDirectory", 4, 4, 2,
        [
            new("toc.dat", 1, new string('a', 64)),
            new("TOC.dat", 1, new string('b', 64))
        ]);
        Assert.Throws<InvalidDataException>(() =>
            RestoreRunExecutor.ValidateDirectoryManifest(manifest, new LogicalBackupOptions()));
    }

    private static async Task<List<ProducedArtifact>> MaterializeAsync(IBackupArtifactProducer producer)
    {
        var result = new List<ProducedArtifact>();
        await foreach (var artifact in producer.ProduceAsync(CancellationToken.None)) result.Add(artifact);
        return result;
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        return memory.ToArray();
    }
}
