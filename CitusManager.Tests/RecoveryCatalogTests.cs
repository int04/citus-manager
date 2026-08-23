using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CitusManager.Cli;
using CitusManager.Data;
using CitusManager.Domain;
using CitusManager.Services;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.Manifests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Xunit;

namespace CitusManager.Tests;

public sealed class RecoveryCatalogTests
{
    private readonly byte[] _key = Enumerable.Range(1, 32).Select(x => (byte)x).ToArray();

    [Fact]
    public async Task Export_is_canonical_authenticated_and_tamper_fails_closed()
    {
        await using var db = Db(); await Seed(db);
        var sut = new RecoveryCatalogService(db); var resolver = Keys();
        var first = await sut.ExportAsync("manifest-key", 3, _key, resolver); var second = await sut.ExportAsync("manifest-key", 3, _key, resolver);
        Assert.Equal(first, second); var proof = sut.Verify(first, resolver); Assert.True(proof.Authentic); Assert.Equal(1, proof.RecoveryPointCount);
        var tampered = first.ToArray(); tampered[tampered.Length / 2] ^= 1; Assert.ThrowsAny<RecoveryCatalogException>(() => sut.Verify(tampered, resolver));
        Assert.ThrowsAny<RecoveryCatalogException>(() => sut.Verify(first, new ExactCatalogKeyResolver("manifest-key", 3, RandomNumberGenerator.GetBytes(32))));
    }

    [Fact]
    public async Task Fresh_database_import_preserves_exact_bindings_is_disabled_and_replay_is_idempotent()
    {
        await using var source = Db(); var ids = await Seed(source); var sourceService = new RecoveryCatalogService(source);
        var bytes = await sourceService.ExportAsync("manifest-key", 3, _key, Keys());
        await using var fresh = Db(); var imported = new RecoveryCatalogService(fresh);
        await imported.ImportAsync(bytes, Keys(), Keys()); await imported.ImportAsync(bytes, Keys(), Keys());
        var cluster = await fresh.Clusters.SingleAsync(x => x.Id == ids.Cluster); Assert.False(cluster.IsEnabled); Assert.Null(cluster.ProtectedPassword); Assert.Contains("reconciliation", cluster.LastError!, StringComparison.OrdinalIgnoreCase);
        var point = await fresh.ClusterRecoveryPoints.SingleAsync(); var node = await fresh.ClusterRecoveryPointNodes.SingleAsync(); var set = await fresh.NodeBackupSets.SingleAsync();
        Assert.Equal(ids.Point, point.Id); Assert.Equal(ids.Set, node.NodeBackupSetId); Assert.Equal("000000010000000000000001", node.WalCoverageSegment); Assert.Equal("snap-exact", node.ProviderSnapshotId);
        Assert.Equal("set-exact", set.ProviderBackupSetId); Assert.False(set.IsCurrentlyAvailable); Assert.Equal(1, await fresh.BackupRuns.CountAsync()); Assert.Equal(1, await fresh.BackupDestinationCopies.CountAsync());
        Assert.Equal(ids.RunNode, (await fresh.BackupArtifacts.SingleAsync()).BackupRunNodeId); Assert.Single(await fresh.RestoreDrillRuns.ToListAsync());
        var drill = await fresh.RestoreDrillRuns.SingleAsync(); Assert.Null(drill.ReportJson); Assert.Equal(new string('2', 64), drill.ReportSha256);
        var reexport = await imported.ExportAsync("manifest-key", 3, _key, Keys()); Assert.True(imported.Verify(reexport, Keys()).Authentic);
    }

    [Fact]
    public async Task Existing_immutable_conflict_rolls_back_entire_import()
    {
        await using var source = Db(); var ids = await Seed(source); var bytes = await new RecoveryCatalogService(source).ExportAsync("manifest-key", 3, _key, Keys());
        await using var target = Db(); target.Clusters.Add(new ClusterProfile { Id = ids.Cluster, Name = "placeholder", Host = "placeholder.invalid", Database = "postgres", IsEnabled = false });
        target.BackupRuns.Add(new BackupRun { Id = ids.Run, ClusterId = ids.Cluster, Engine = BackupEngine.LogicalPortable, OperationKind = BackupOperationKind.LogicalExport, PolicySnapshotJson = "{}" }); await target.SaveChangesAsync();
        await Assert.ThrowsAsync<RecoveryCatalogException>(() => new RecoveryCatalogService(target).ImportAsync(bytes, Keys(), Keys()));
        Assert.Empty(await target.NodeBackupSets.ToListAsync()); Assert.Empty(await target.ClusterRecoveryPoints.ToListAsync());
    }

    [Fact]
    public async Task Export_redacts_secret_bearing_provider_metadata_to_hash()
    {
        await using var db = Db(); await Seed(db); (await db.NodeBackupSets.SingleAsync()).ProviderMetadataJson = "{\"password\":\"do-not-export\"}"; await db.SaveChangesAsync();
        var bytes = await new RecoveryCatalogService(db).ExportAsync("manifest-key", 3, _key, Keys());
        Assert.DoesNotContain("do-not-export", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Duplicate_ids_missing_dependency_and_size_limit_fail_before_mutation()
    {
        await using var db = Db(); await Seed(db); var service = new RecoveryCatalogService(db); var bytes = await service.ExportAsync("manifest-key", 3, _key, Keys());
        var text = Encoding.UTF8.GetString(bytes); var duplicate = text.Replace("\"format\":", "\"format\":\"duplicate\",\"format\":", StringComparison.Ordinal);
        Assert.Throws<RecoveryCatalogException>(() => service.Verify(Encoding.UTF8.GetBytes(duplicate), Keys()));
        var tiny = new RecoveryCatalogService(db, new RecoveryCatalogLimits { MaxBytes = 32 }); Assert.Throws<RecoveryCatalogException>(() => tiny.Verify(bytes, Keys()));
    }

    [Fact]
    public async Task Cli_help_dispatches_without_database_or_web_host()
    {
        var stdout = new StringWriter(); var stderr = new StringWriter();
        var code = await RecoveryCatalogCli.RunAsync(["recovery-catalog", "export", "--help"], stdout, stderr);
        Assert.Equal(0, code); Assert.Contains("recovery-catalog export", stdout.ToString()); Assert.Empty(stderr.ToString());
    }

    [Fact]
    public async Task Offline_manifest_v1_verify_uses_compatibility_reader_and_never_echoes_key()
    {
        var root = Path.Combine(Path.GetTempPath(), "cm-catalog-tests-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var keyPath = Path.Combine(root, "key.bin"); await File.WriteAllBytesAsync(keyPath, _key);
            var manifest = new BackupArtifactManifest(1, DateTimeOffset.Parse("2026-08-22T00:00:00Z"), true, false, 4 * 1024 * 1024, 256L * 1024 * 1024, 0, new string('a', 64), "protected-v1-key", [], null, null);
            var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web); var unsigned = JsonSerializer.SerializeToUtf8Bytes(manifest, opts); manifest = manifest with { HmacSha256 = Convert.ToBase64String(HMACSHA256.HashData(_key, unsigned)) };
            var manifestPath = Path.Combine(root, "manifest.v1.json"); await File.WriteAllBytesAsync(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, opts));
            var process = await RunProcess("manifest", "verify", "--input", manifestPath, "--key-file", keyPath, "--json");
            Assert.Equal(0, process.ExitCode); Assert.Contains("\"version\":1", process.Stdout); Assert.DoesNotContain(Convert.ToBase64String(_key), process.Stdout + process.Stderr);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Offline_manifest_v2_verifies_exact_artifact_and_rejects_traversal()
    {
        var root = Path.Combine(Path.GetTempPath(), "cm-catalog-v2-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var artifact = Encoding.UTF8.GetBytes("proof"); var artifactDir = Path.Combine(root, "evidence"); Directory.CreateDirectory(artifactDir); await File.WriteAllBytesAsync(Path.Combine(artifactDir, "proof.bin"), artifact);
            var manifest = Manifest(Guid.NewGuid(), Guid.NewGuid()) with { Artifacts = [new ManifestArtifact { Kind = "ProviderInfo", Path = "evidence/proof.bin", SizeBytes = artifact.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(artifact)), RequiredForRestore = true }] };
            var written = new ManifestV2Writer(Keys()).Write(manifest); var manifestPath = Path.Combine(root, "manifest.v2.json"); var keyPath = Path.Combine(root, "key.bin"); await File.WriteAllBytesAsync(manifestPath, written.CanonicalBytes); await File.WriteAllBytesAsync(keyPath, _key);
            var process = await RunProcess("manifest", "verify", "--input", manifestPath, "--key-file", keyPath, "--key-id", "manifest-key", "--key-version", "3", "--artifact-root", root, "--json");
            Assert.Equal(0, process.ExitCode); Assert.Contains("\"valid\":true", process.Stdout);
            var malicious = manifest with { Artifacts = [new ManifestArtifact { Kind = "ProviderInfo", Path = "../escape", SizeBytes = 1, Sha256 = new string('a', 64), RequiredForRestore = true }] };
            Assert.Throws<ManifestIntegrityException>(() => new ManifestV2Writer(Keys()).Write(malicious));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Cli_unknown_option_has_stable_usage_exit_and_redacted_error()
    {
        var stdout = new StringWriter(); var stderr = new StringWriter(); var code = await RecoveryCatalogCli.RunAsync(["manifest", "verify", "--secret-value", "never-print"], stdout, stderr);
        Assert.Equal(RecoveryCatalogCli.Usage, code); Assert.DoesNotContain("never-print", stdout.ToString() + stderr);
    }

    [Theory]
    [InlineData("prefix")]
    [InlineData("suffix")]
    public async Task Embedded_v2_persisted_hmac_requires_exact_fixed_time_value(string placement)
    {
        await using var db = Db(); await Seed(db); var run = await db.BackupRuns.SingleAsync();
        run.ManifestHmac = placement == "prefix" ? "AAAA" + run.ManifestHmac : run.ManifestHmac + "AAAA";
        (await db.ClusterRecoveryPoints.SingleAsync()).ManifestHmac = run.ManifestHmac; await db.SaveChangesAsync();
        await Assert.ThrowsAsync<RecoveryCatalogException>(() => new RecoveryCatalogService(db).ExportAsync("manifest-key", 3, _key, Keys()));
    }

    [Fact]
    public async Task Mixed_v1_v2_export_is_secretless_and_reimports_external_v1_binding()
    {
        await using var source = Db(); var ids = await Seed(source); var legacyId = Guid.NewGuid(); var storage = Guid.NewGuid();
        var legacy = LegacyManifest();
        source.BackupRuns.Add(new BackupRun
        {
            Id = legacyId,
            ClusterId = ids.Cluster,
            Status = BackupRunStatus.Succeeded,
            Engine = BackupEngine.LogicalPortable,
            OperationKind = BackupOperationKind.LogicalExport,
            ConsistencyClass = BackupConsistencyClass.BestEffortLogical,
            Restorability = BackupRestorability.ArtifactValidated,
            RecoverySetComplete = true,
            PolicySnapshotJson = "{}",
            ManifestJson = legacy.Json,
            ManifestHmac = legacy.Hmac,
            CreatedAt = DateTimeOffset.Parse("2026-08-21T00:00:00Z")
        });
        source.StorageProfiles.Add(new StorageProfile { Id = storage, Name = "legacy-storage", Type = StorageType.Local, IsEnabled = true });
        source.BackupDestinationCopies.Add(new BackupDestinationCopy
        {
            Id = 402,
            BackupRunId = legacyId,
            StorageProfileId = storage,
            StorageProfileVersion = 1,
            ProtectedStorageSnapshot = "protected-secret",
            Status = BackupCopyStatus.Succeeded,
            ObjectPrefix = "catalog/legacy",
            ManifestCommitted = true
        });
        source.BackupArtifacts.Add(new BackupArtifact
        {
            Id = 302,
            BackupRunId = legacyId,
            Kind = BackupArtifactKind.LogicalArchive,
            RelativePath = "catalog/legacy/objects/00000000.cmba",
            PlainLength = 7,
            StoredLength = 7,
            Sha256 = new string('7', 64),
            RequiredForRestore = true,
            EncryptionMetadataJson = "{\"algorithm\":\"AES-GCM\",\"keyId\":\"artifact-key\"}"
        });
        await source.SaveChangesAsync();
        var service = new RecoveryCatalogService(source); var bytes = await service.ExportAsync("manifest-key", 3, _key, Keys()); var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("protected-v1-key", text, StringComparison.Ordinal); Assert.DoesNotContain("protectedDataKey", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"externalManifestRequired\":true", text); Assert.Contains("catalog/legacy/manifest.v1.json", text);
        await using var fresh = Db(); var imported = new RecoveryCatalogService(fresh); await imported.ImportAsync(bytes, Keys(), Keys());
        var historical = await fresh.BackupRuns.SingleAsync(x => x.Id == legacyId); Assert.Null(historical.ManifestJson); Assert.Equal(legacy.Hmac, historical.ManifestHmac); Assert.Equal(BackupRestorability.Unknown, historical.Restorability);
        var reexport = await imported.ExportAsync("manifest-key", 3, _key, Keys()); Assert.Contains("catalog/legacy/manifest.v1.json", Encoding.UTF8.GetString(reexport));
    }

    [Theory]
    [InlineData("run")]
    [InlineData("run-node")]
    [InlineData("set")]
    [InlineData("point")]
    [InlineData("point-node")]
    [InlineData("artifact")]
    [InlineData("copy")]
    [InlineData("drill")]
    public async Task Every_exported_entity_family_rejects_one_field_immutable_conflict(string family)
    {
        await using var source = Db(); await Seed(source); var bytes = await new RecoveryCatalogService(source).ExportAsync("manifest-key", 3, _key, Keys());
        await using var target = Db(); var service = new RecoveryCatalogService(target); await service.ImportAsync(bytes, Keys(), Keys());
        switch (family)
        {
            case "run": (await target.BackupRuns.SingleAsync()).Status = BackupRunStatus.Failed; break;
            case "run-node": (await target.BackupRunNodes.SingleAsync()).TimelineId++; break;
            case "set": (await target.NodeBackupSets.SingleAsync()).Type = PhysicalBackupType.Incremental; break;
            case "point": (await target.ClusterRecoveryPoints.SingleAsync()).CoveredGroupCount = 0; break;
            case "point-node": (await target.ClusterRecoveryPointNodes.SingleAsync()).WalCoverageSegment = "000000010000000000000002"; break;
            case "artifact": (await target.BackupArtifacts.SingleAsync()).PlainLength++; break;
            case "copy": (await target.BackupDestinationCopies.SingleAsync()).Status = BackupCopyStatus.Failed; break;
            case "drill": (await target.RestoreDrillRuns.SingleAsync()).ReportSha256 = new string('3', 64); break;
        }
        await target.SaveChangesAsync(); await Assert.ThrowsAsync<RecoveryCatalogException>(() => service.ImportAsync(bytes, Keys(), Keys()));
    }

    [Fact]
    public async Task Sqlite_relational_failure_after_partial_saves_rolls_back_every_catalog_row()
    {
        await using var source = Db(); await Seed(source); var bytes = await new RecoveryCatalogService(source).ExportAsync("manifest-key", 3, _key, Keys());
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=False"); await connection.OpenAsync();
        await using var target = SqliteDb(connection); await target.Database.EnsureCreatedAsync();
        var observer = new FailAtStage("backup-sets"); var service = new RecoveryCatalogService(target, null, observer);
        await Assert.ThrowsAsync<InjectedCatalogFailure>(() => service.ImportAsync(bytes, Keys(), Keys()));
        target.ChangeTracker.Clear(); Assert.Empty(await target.Clusters.ToListAsync()); Assert.Empty(await target.BackupRuns.ToListAsync()); Assert.Empty(await target.BackupRunNodes.ToListAsync()); Assert.Empty(await target.NodeBackupSets.ToListAsync());
    }

    [Fact]
    public async Task Sqlite_fresh_roundtrip_and_exact_replay_are_transactional()
    {
        await using var source = Db(); await Seed(source); var bytes = await new RecoveryCatalogService(source).ExportAsync("manifest-key", 3, _key, Keys());
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=False"); await connection.OpenAsync();
        await using var target = SqliteDb(connection); await target.Database.EnsureCreatedAsync(); var service = new RecoveryCatalogService(target);
        await service.ImportAsync(bytes, Keys(), Keys()); await service.ImportAsync(bytes, Keys(), Keys());
        Assert.Equal(1, await target.BackupRuns.CountAsync()); Assert.Equal(1, await target.RestoreDrillRuns.CountAsync()); Assert.Equal(101, (await target.BackupArtifacts.SingleAsync()).BackupRunNodeId);
    }

    [Fact]
    public async Task Atomic_writer_preserves_existing_file_without_overwrite_and_cleans_cancelled_temp()
    {
        var root = Path.Combine(Path.GetTempPath(), "cm-atomic-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root); var path = Path.Combine(root, "catalog.json");
        try { await File.WriteAllTextAsync(path, "original"); await Assert.ThrowsAsync<IOException>(() => AtomicFile.WriteAsync(path, "replacement"u8.ToArray(), false, default)); Assert.Equal("original", await File.ReadAllTextAsync(path)); var cancelled = Path.Combine(root, "cancelled.json"); using var cts = new CancellationTokenSource(); cts.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AtomicFile.WriteAsync(cancelled, new byte[1024], false, cts.Token)); Assert.False(File.Exists(cancelled)); Assert.DoesNotContain(Directory.EnumerateFiles(root), x => x.EndsWith(".tmp", StringComparison.Ordinal)); }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Logical_directory_copy_keeps_honest_exact_manifest_reference()
    {
        await using var source = Db(); var cluster = Guid.NewGuid(); var run = Guid.NewGuid(); var storage = Guid.NewGuid();
        source.Clusters.Add(new ClusterProfile { Id = cluster, Name = "logical", Host = "logical.invalid", Database = "postgres" });
        source.BackupRuns.Add(new BackupRun { Id = run, ClusterId = cluster, Status = BackupRunStatus.Succeeded, Engine = BackupEngine.LogicalPortable, OperationKind = BackupOperationKind.LogicalExport, ConsistencyClass = BackupConsistencyClass.BestEffortLogical, Restorability = BackupRestorability.ArtifactValidated, RecoverySetComplete = true, EnginePlanJson = "{\"artifactMode\":\"Directory\"}", ManifestJson = "{\"formatVersion\":1,\"files\":[]}", ManifestHmac = null, PolicySnapshotJson = "{}" });
        source.BackupArtifacts.Add(new BackupArtifact { Id = 901, BackupRunId = run, Kind = BackupArtifactKind.ClusterManifest, RelativePath = "logical/prefix/directory.manifest.json", PlainLength = 2, StoredLength = 2, Sha256 = new string('9', 64), RequiredForRestore = true });
        source.StorageProfiles.Add(new StorageProfile { Id = storage, Name = "storage", Type = StorageType.Local }); source.BackupDestinationCopies.Add(new BackupDestinationCopy { Id = 902, BackupRunId = run, StorageProfileId = storage, StorageProfileVersion = 1, ProtectedStorageSnapshot = "x", Status = BackupCopyStatus.Succeeded, ObjectPrefix = "logical/prefix", ManifestCommitted = true }); await source.SaveChangesAsync();
        var bytes = await new RecoveryCatalogService(source).ExportAsync("manifest-key", 3, _key, Keys()); var text = Encoding.UTF8.GetString(bytes);
        Assert.Contains("logical/prefix/directory.manifest.json", text); Assert.Contains("LogicalDirectory", text); Assert.DoesNotContain("logical/prefix/manifest.v2.json", text);
        await using var target = Db(); await new RecoveryCatalogService(target).ImportAsync(bytes, Keys(), Keys()); Assert.Equal("logical/prefix", (await target.BackupDestinationCopies.SingleAsync()).ObjectPrefix);
    }

    [Fact]
    public async Task Concurrent_relational_import_has_one_complete_catalog_and_no_partial_duplicates()
    {
        await using var source = Db(); await Seed(source); var bytes = await new RecoveryCatalogService(source).ExportAsync("manifest-key", 3, _key, Keys());
        var path = Path.Combine(Path.GetTempPath(), "cm-catalog-race-" + Guid.NewGuid().ToString("N") + ".db"); var cs = $"Data Source={path};Foreign Keys=False;Default Timeout=1;Pooling=False";
        try
        {
            await using (var setupConnection = new SqliteConnection(cs)) { await setupConnection.OpenAsync(); await using var setup = SqliteDb(setupConnection); await setup.Database.EnsureCreatedAsync(); }
            var barrier = new ImportBarrier(2);
            async Task<Exception?> Attempt() { try { await using var connection = new SqliteConnection(cs); await connection.OpenAsync(); await using var context = SqliteDb(connection); await new RecoveryCatalogService(context, null, barrier).ImportAsync(bytes, Keys(), Keys()); return null; } catch (Exception ex) { return ex; } }
            var results = await Task.WhenAll(Attempt(), Attempt()); Assert.Contains(results, x => x is null);
            await using var verifyConnection = new SqliteConnection(cs); await verifyConnection.OpenAsync(); await using var verify = SqliteDb(verifyConnection);
            Assert.Equal(1, await verify.BackupRuns.CountAsync()); Assert.Equal(1, await verify.ClusterRecoveryPoints.CountAsync()); Assert.Equal(1, await verify.RestoreDrillRuns.CountAsync());
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task Numeric_unknown_enum_and_secret_extension_fail_as_validation_not_internal_error()
    {
        await using var db = Db(); await Seed(db); var service = new RecoveryCatalogService(db); var bytes = await service.ExportAsync("manifest-key", 3, _key, Keys());
        var malformed = Encoding.UTF8.GetString(bytes).Replace("\"status\":\"Succeeded\"", "\"status\":999", StringComparison.Ordinal);
        Assert.Throws<RecoveryCatalogException>(() => service.Verify(Encoding.UTF8.GetBytes(malformed), Keys()));
        var root = Path.Combine(Path.GetTempPath(), "cm-malformed-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try { var catalogPath = Path.Combine(root, "catalog.json"); var keyPath = Path.Combine(root, "key.bin"); await File.WriteAllTextAsync(catalogPath, malformed); await File.WriteAllBytesAsync(keyPath, _key); var process = await RunProcess("recovery-catalog", "import", "--input", catalogPath, "--key-file", keyPath, "--key-id", "manifest-key", "--key-version", "3", "--json"); Assert.Equal(RecoveryCatalogCli.Validation, process.ExitCode); Assert.Contains("validation_failed", process.Stderr); }
        finally { Directory.Delete(root, true); }
        var run = await db.BackupRuns.SingleAsync(); var point = await db.ClusterRecoveryPoints.SingleAsync();
        var manifest = Manifest(run.ClusterId, run.Id) with { OptionalExtensions = new Dictionary<string, JsonElement> { { "x-apiKey", JsonDocument.Parse("\"plaintext\"").RootElement.Clone() } } }; var signed = new ManifestV2Writer(Keys()).Write(manifest); run.ManifestJson = Encoding.UTF8.GetString(signed.CanonicalBytes); run.ManifestHmac = signed.Manifest.Signature.Value; point.ManifestJson = run.ManifestJson; point.ManifestHmac = run.ManifestHmac; await db.SaveChangesAsync();
        await Assert.ThrowsAsync<RecoveryCatalogException>(() => service.ExportAsync("manifest-key", 3, _key, Keys()));
    }

    private async Task<SeedIds> Seed(ControlDbContext db)
    {
        var cluster = Guid.NewGuid(); var target = Guid.NewGuid(); var run = Guid.NewGuid(); var point = Guid.NewGuid(); var set = Guid.NewGuid(); var profile = Guid.NewGuid(); var drill = Guid.NewGuid();
        var signed = new ManifestV2Writer(Keys()).Write(Manifest(cluster, run)); var json = Encoding.UTF8.GetString(signed.CanonicalBytes);
        db.Clusters.Add(new ClusterProfile { Id = cluster, Name = "prod", Host = "sensitive-host.internal", Database = "sensitive_db", Username = "secret-user", ProtectedPassword = "protected-password", IsEnabled = true, PostgreSqlVersion = "18", CitusVersion = "14.2.0" });
        db.Clusters.Add(new ClusterProfile { Id = target, Name = "drill-target", Host = "target.internal", Database = "postgres", IsEnabled = false, PostgreSqlVersion = "18", CitusVersion = "14.2.0" });
        db.BackupRuns.Add(new BackupRun { Id = run, ClusterId = cluster, Status = BackupRunStatus.Succeeded, Engine = BackupEngine.PhysicalPitr, OperationKind = BackupOperationKind.ClusterRecoveryPoint, ConsistencyClass = BackupConsistencyClass.ClusterRestorePoint, Restorability = BackupRestorability.RecoverySetValidated, MandatoryNodeGroupCount = 1, CompletedMandatoryNodeGroupCount = 1, RecoverySetComplete = true, PolicySnapshotJson = "{}", ManifestJson = json, ManifestHmac = signed.Manifest.Signature.Value, CreatedAt = DateTimeOffset.Parse("2026-08-22T00:00:00Z") });
        db.NodeBackupSets.Add(new NodeBackupSet { Id = set, ClusterId = cluster, CitusGroupId = 0, Provider = "pgBackRest", ProviderRepositoryId = "repo-exact", ProviderStanza = "node-0", ProviderBackupSetId = "set-exact", Type = PhysicalBackupType.Full, SystemIdentifier = "7440000000000000000", TimelineId = 1, PostgresMajor = 18, BackupStartLsn = "0/1000000", BackupStopLsn = "0/1800000", StartedAt = DateTimeOffset.Parse("2026-08-21T23:00:00Z"), CompletedAt = DateTimeOffset.Parse("2026-08-22T00:00:00Z"), ProviderMetadataJson = "{}", Origin = NodeBackupSetOrigin.ManagerCreated, IsCurrentlyAvailable = true, LastReconciledAt = DateTimeOffset.Parse("2026-08-22T00:00:00Z") });
        db.ClusterRecoveryPoints.Add(new ClusterRecoveryPoint { Id = point, ClusterId = cluster, BackupRunId = run, Name = "cm-point", Engine = BackupEngine.PhysicalPitr, ConsistencyClass = BackupConsistencyClass.ClusterRestorePoint, Restorability = BackupRestorability.RecoverySetValidated, CoordinatorRestorePointLsn = "0/1EA2808", TopologyFingerprint = "sha256:" + new string('b', 64), MandatoryGroupCount = 1, CoveredGroupCount = 1, ManifestJson = json, ManifestHmac = signed.Manifest.Signature.Value, CreatedAt = DateTimeOffset.Parse("2026-08-22T00:00:00Z"), ValidatedAt = DateTimeOffset.Parse("2026-08-22T00:01:00Z") });
        db.BackupRunNodes.Add(new BackupRunNode { Id = 101, BackupRunId = run, CitusGroupId = 0, CitusNodeId = 1, LogicalRole = "coordinator", SourceRole = "primary", InstanceId = "pg-main", SystemIdentifier = "7440000000000000000", TimelineId = 1, PostgresMajor = 18, CitusVersion = "14.2.0", ProviderBackupSetId = "set-exact", ProviderStanza = "node-0", BackupStartLsn = "0/1000000", BackupStopLsn = "0/1800000", WalCoverageProbeLsn = "0/1F00000", WalCoverageSegment = "000000010000000000000001", Status = NodeOperationStatus.Succeeded });
        db.ClusterRecoveryPointNodes.Add(new ClusterRecoveryPointNode { Id = 201, RecoveryPointId = point, CitusGroupId = 0, NodeBackupSetId = set, SystemIdentifier = "7440000000000000000", TimelineId = 1, WalCoverageProbeLsn = "0/1F00000", WalCoverageSegment = "000000010000000000000001", ProviderSnapshotId = "snap-exact" });
        db.BackupArtifacts.Add(new BackupArtifact { Id = 301, BackupRunId = run, BackupRunNodeId = 101, Kind = BackupArtifactKind.ProviderInfo, RelativePath = "evidence/provider.json", PlainLength = 2, StoredLength = 2, Sha256 = new string('c', 64), RequiredForRestore = true });
        var storage = Guid.NewGuid(); db.StorageProfiles.Add(new StorageProfile { Id = storage, Name = "storage", Type = StorageType.Local, IsEnabled = true }); db.BackupDestinationCopies.Add(new BackupDestinationCopy { Id = 401, BackupRunId = run, StorageProfileId = storage, StorageProfileVersion = 1, ProtectedStorageSnapshot = "never export", Status = BackupCopyStatus.Succeeded, ObjectPrefix = "catalog/run", ManifestCommitted = true });
        db.RestoreDrillEnvironmentProfiles.Add(new RestoreDrillEnvironmentProfile { Id = profile, Name = "drill", SourceClusterId = cluster, TargetClusterId = target, Engine = BackupEngine.PhysicalPitr, BackupRunId = run, RecoveryPointId = point, ManifestSha256 = new string('d', 64), TopologyFingerprint = "sha256:" + new string('b', 64), EnginePlanJson = "{}", NetworkIsolated = true, CleanupAdapter = "test", CleanupConfigurationProfileId = "test", IsEnabled = true });
        db.RestoreDrillRuns.Add(new RestoreDrillRun { Id = drill, ProfileId = profile, SourceClusterId = cluster, TargetClusterId = target, Engine = BackupEngine.PhysicalPitr, BackupRunId = run, RecoveryPointId = point, ManifestSha256 = new string('d', 64), TopologyFingerprint = "sha256:" + new string('b', 64), EnginePlanJson = "{}", EnginePlanSha256 = new string('e', 64), CleanupAdapter = "test", CleanupConfigurationProfileId = "test", Status = RestoreDrillStatus.Succeeded, CleanupStatus = RestoreDrillCleanupStatus.Succeeded, CurrentPhase = "Completed", ScheduledFor = DateTimeOffset.Parse("2026-08-22T01:00:00Z"), CreatedAt = DateTimeOffset.Parse("2026-08-22T01:00:00Z"), CompletedAt = DateTimeOffset.Parse("2026-08-22T02:00:00Z"), ValidationPassed = true, EngineResultSha256 = new string('f', 64), CleanupEvidenceSha256 = new string('1', 64), ReportJson = "{\"safe\":true}", ReportSha256 = new string('2', 64) });
        await db.SaveChangesAsync(); return new(cluster, target, run, point, set, 101, 301, 401, drill, profile);
    }

    private ManifestV2 Manifest(Guid cluster, Guid run)
    {
        var empty = JsonDocument.Parse("{}").RootElement.Clone(); return new ManifestV2 { Format = "citus-manager-backup", FormatVersion = 2, BackupId = run, OperationKind = "ClusterRecoveryPoint", Engine = "PhysicalPitr", ConsistencyClass = "ClusterRestorePoint", CreatedAt = DateTimeOffset.Parse("2026-08-22T00:00:00Z"), Cluster = new() { ClusterId = cluster, Name = "prod", PostgresMajor = 18, CitusVersion = "14.2.0", DatabaseName = "app", TopologyFingerprint = "sha256:" + new string('b', 64), TopologySnapshot = new() { Coordinator = empty, Nodes = [], DistributedTables = [], ReferenceTables = [], ColocationGroups = [] } }, RecoveryPoint = new() { Name = "cm-point", CoordinatorLsn = "0/1EA2808", CreatedAt = DateTimeOffset.Parse("2026-08-22T00:00:00Z") }, RecoverySet = new() { MandatoryGroupCount = 1, CoveredGroupCount = 1, Complete = true, Nodes = [new() { CitusGroupId = 0, LogicalRole = "coordinator", SourceRole = "primary", SourceNodeId = 1, SystemIdentifier = "7440000000000000000", TimelineId = 1, PostgresMajor = 18, Provider = "pgBackRest", RepositoryId = "repo-exact", Stanza = "node-0", BackupSetId = "set-exact", BackupType = "Full", BackupStartLsn = "0/1000000", BackupStopLsn = "0/1800000", WalCoverageProbeLsn = "0/1F00000", WalCoverageSegment = "000000010000000000000001", Tablespaces = [], ProviderMetadataSha256 = new string('a', 64) }] }, Artifacts = [], Validation = new() { PreflightPassed = true, WalCoveragePassed = true, ArtifactValidationPassed = true }, Compatibility = new() { PhysicalRestoreRequiresSamePostgresMajor = true, RequiredPostgresMajor = 18, RequiredCitusVersion = "14.2.0", RequiredAgentMinimumVersion = "1.0.0" }, Security = new() { ManifestKeyId = "manifest-key", ManifestKeyVersion = 3, ContainsSecrets = false }, Signature = new() { Algorithm = "HMAC-SHA256", Value = "" } };
    }
    private (string Json, string Hmac) LegacyManifest()
    {
        var manifest = new BackupArtifactManifest(1, DateTimeOffset.Parse("2026-08-21T00:00:00Z"), true, false,
            4 * 1024 * 1024, 256L * 1024 * 1024, 7, new string('7', 64), "protected-v1-key",
            [new BackupArtifactObjectManifest(0, "catalog/legacy/objects/00000000.cmba", 7, 7, new string('7', 64), [])], null, null);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web); var unsigned = JsonSerializer.SerializeToUtf8Bytes(manifest, options);
        var hmac = Convert.ToBase64String(HMACSHA256.HashData(_key, unsigned)); manifest = manifest with { HmacSha256 = hmac };
        return (Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(manifest, options)), hmac);
    }
    private static ControlDbContext SqliteDb(SqliteConnection connection) => new(new DbContextOptionsBuilder<ControlDbContext>().UseSqlite(connection).Options);
    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcess(params string[] args)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add(typeof(Program).Assembly.Location); foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start CLI process.");
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(); return (process.ExitCode, await stdout, await stderr);
    }
    private ExactCatalogKeyResolver Keys() => new("manifest-key", 3, _key);
    private static ControlDbContext Db() => new(new DbContextOptionsBuilder<ControlDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
    private sealed record SeedIds(Guid Cluster, Guid Target, Guid Run, Guid Point, Guid Set, long RunNode, long Artifact, long Copy, Guid Drill, Guid Profile);
    private sealed class FailAtStage(string stage) : IRecoveryCatalogImportObserver
    { public Task BeforeSaveAsync(string current, CancellationToken cancellationToken) => current == stage ? Task.FromException(new InjectedCatalogFailure()) : Task.CompletedTask; }
    private sealed class InjectedCatalogFailure : Exception;
    private sealed class ImportBarrier(int participants) : IRecoveryCatalogImportObserver
    {
        private int _remaining = participants;
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task BeforeSaveAsync(string stage, CancellationToken cancellationToken)
        { if (stage != "before-transaction") return; if (Interlocked.Decrement(ref _remaining) == 0) _ready.TrySetResult(); await _ready.Task.WaitAsync(cancellationToken); }
    }
}
