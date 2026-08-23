using CitusManager.Contracts;
using CitusManager.Domain;
using CitusManager.Security;
using CitusManager.Services;
using CitusManager.Services.BackupArtifacts;
using CitusManager.Services.BackupStorage;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using Xunit;

namespace CitusManager.Tests;

public sealed class GlobalsArtifactTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"citus-globals-tests-{Guid.NewGuid():N}");
    private static readonly ClusterProfile Profile = new()
    {
        Name = "cluster", Host = "coordinator", Port = 5432, Database = "app", Username = "backup"
    };

    [Theory]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    public void Globals_dump_excludes_password_hashes_by_default_for_supported_majors(int major)
    {
        var args = PostgresToolRunner.BuildGlobalsDumpArguments(Profile, major, includeRolePasswords: false);

        Assert.Contains("--globals-only", args);
        Assert.Contains("--no-password", args);
        Assert.Contains("--no-role-passwords", args);
        Assert.DoesNotContain(args, x => x.Contains(';') || x.Contains("&&", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(14)]
    [InlineData(18)]
    public void Password_hash_inclusion_is_explicit(int major)
    {
        var args = PostgresToolRunner.BuildGlobalsDumpArguments(Profile, major, includeRolePasswords: true);
        Assert.DoesNotContain("--no-role-passwords", args);
    }

    [Fact]
    public void Globals_restore_is_psql_rc_independent_and_fail_fast()
    {
        var args = PostgresToolRunner.BuildGlobalsRestoreArguments(Profile);
        Assert.Contains("--no-psqlrc", args);
        Assert.Contains("ON_ERROR_STOP=1", args);
        Assert.Contains("VERBOSITY=terse", args);
        Assert.Contains("--no-password", args);
    }

    [Fact]
    public void Role_passwords_without_globals_are_rejected()
    {
        var request = new SaveBackupPolicyRequest { IncludeRolePasswords = true, IncludeGlobals = false };
        Assert.Throws<ArgumentException>(() => BackupService.ValidateLogicalPolicy(request));
    }

    [Fact]
    public void Safe_defaults_do_not_capture_or_restore_globals()
    {
        var policy = new SaveBackupPolicyRequest();
        var restore = new CreateRestoreRunRequest();
        Assert.False(policy.IncludeGlobals);
        Assert.False(policy.IncludeRolePasswords);
        Assert.False(restore.RestoreGlobals);
        Assert.Equal(CitusManager.Contracts.GlobalsConflictPolicy.SkipGlobals, restore.GlobalsConflictPolicy);
    }

    [Fact]
    public void Globals_artifact_is_encrypted_even_when_database_policy_is_plaintext()
    {
        var options = LogicalBackupEngine.CreateGlobalsArtifactOptions(256L * 1024 * 1024, Path.GetTempPath());
        Assert.True(options.Encrypt);
        Assert.Equal(16L * 1024 * 1024, options.ObjectSizeBytes);
    }

    [Fact]
    public void Globals_restore_precedes_database_pre_data()
    {
        var phases = RestoreRunExecutor.LogicalRestorePhaseOrder(restoreGlobals: true);
        Assert.True(phases.IndexOf("Globals") < phases.IndexOf("PreData"));
    }

    [Fact]
    public void Legacy_backup_phase_order_has_no_globals()
    {
        Assert.DoesNotContain("Globals", RestoreRunExecutor.LogicalRestorePhaseOrder(restoreGlobals: false));
    }

    [Fact]
    public void Missing_required_globals_fails_closed()
    {
        Assert.Throws<InvalidDataException>(() => RestoreRunExecutor.ValidateGlobalsManifest(null));
    }

    [Fact]
    public void Same_target_and_non_explicit_conflict_restore_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => RestoreRunExecutor.ValidateGlobalsRestorePolicy(
            true, true, CitusManager.Domain.GlobalsConflictPolicy.FailOnConflict));
        Assert.Throws<InvalidOperationException>(() => RestoreRunExecutor.ValidateGlobalsRestorePolicy(
            true, false, CitusManager.Domain.GlobalsConflictPolicy.SkipGlobals));
    }

    [Fact]
    public async Task Production_globals_writer_and_reader_round_trip_encrypted_sql()
    {
        var sql = System.Text.Encoding.UTF8.GetBytes("CREATE ROLE app_user;\n");
        var (storage, reader, result) = await WriteGlobalsAsync(sql, "roundtrip");

        Assert.True(result.Manifest.Encrypted);
        await using var restored = new MemoryStream();
        await reader.ReadToAsync(result.ManifestKey, storage, restored, _root, CancellationToken.None);
        Assert.Equal(sql, restored.ToArray());
    }

    [Fact]
    public async Task Tampered_globals_object_is_rejected_before_psql_consumer_receives_bytes()
    {
        var (storage, reader, result) = await WriteGlobalsAsync(
            System.Text.Encoding.UTF8.GetBytes("ALTER ROLE app_user PASSWORD 'SCRAM-SHA-256$secret';\n"), "object-tamper");
        var objectPath = Path.Combine(_root, result.Manifest.Objects[0].Key.Replace('/', Path.DirectorySeparatorChar));
        await using (var file = new FileStream(objectPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            file.Position = file.Length - 1;
            var value = file.ReadByte();
            file.Position = file.Length - 1;
            file.WriteByte((byte)(value ^ 0xff));
        }
        await using var psqlInput = new MemoryStream();

        await Assert.ThrowsAsync<BackupArtifactIntegrityException>(() =>
            reader.ReadToAsync(result.ManifestKey, storage, psqlInput, _root, CancellationToken.None));
        Assert.Equal(0, psqlInput.Length);
    }

    [Fact]
    public async Task Tampered_globals_manifest_is_rejected_before_psql_consumer_receives_bytes()
    {
        var (storage, reader, result) = await WriteGlobalsAsync(
            System.Text.Encoding.UTF8.GetBytes("CREATE ROLE app_user;\n"), "manifest-tamper");
        var manifestPath = Path.Combine(_root, result.ManifestKey.Replace('/', Path.DirectorySeparatorChar));
        var json = await File.ReadAllTextAsync(manifestPath);
        await File.WriteAllTextAsync(manifestPath,
            json.Replace("\"applicationConsistent\":false", "\"applicationConsistent\":true", StringComparison.Ordinal));
        await using var psqlInput = new MemoryStream();

        await Assert.ThrowsAsync<BackupArtifactIntegrityException>(() =>
            reader.ReadToAsync(result.ManifestKey, storage, psqlInput, _root, CancellationToken.None));
        Assert.Equal(0, psqlInput.Length);
    }

    [Fact]
    public async Task Missing_required_globals_prevents_composite_manifest_commit()
    {
        Directory.CreateDirectory(_root);
        var storage = new LocalBackupStorageProvider(new(_root));
        var primary = Descriptor("run/database.bin", [1], required: true);
        var missingGlobals = Descriptor("run/globals/object.cmba", [2], required: true) with
        {
            OpenStoredReadAsync = _ => new ValueTask<Stream>(File.OpenRead(Path.Combine(_root, "missing.cmba")))
        };
        var commitMarker = Descriptor("run/manifest.json", [3], required: true, commitLast: true);
        var result = await new ArtifactCommitter().CommitAsync(new(
            new DescriptorBackupArtifactProducer([primary, missingGlobals, commitMarker]),
            [new("destination", storage, ArtifactDestinationRequirement.RequiredCandidate)]), CancellationToken.None);

        Assert.False(result.RequiredDestinationsSatisfied);
        Assert.False(await storage.ExistsAsync("run/manifest.json", CancellationToken.None));
    }

    [Fact]
    public async Task Legacy_no_globals_artifact_set_still_commits()
    {
        Directory.CreateDirectory(_root);
        var storage = new LocalBackupStorageProvider(new(_root));
        var result = await new ArtifactCommitter().CommitAsync(new(
            new DescriptorBackupArtifactProducer([
                Descriptor("legacy/database.bin", [1, 2], required: true),
                Descriptor("legacy/manifest.v1.json", [3], required: true, commitLast: true)]),
            [new("destination", storage, ArtifactDestinationRequirement.RequiredCandidate)]), CancellationToken.None);

        Assert.True(result.RequiredDestinationsSatisfied);
        Assert.True(await storage.ExistsAsync("legacy/manifest.v1.json", CancellationToken.None));
    }

    [Fact]
    public void Fallback_root_without_globals_remains_valid_for_legacy_only()
    {
        var root = Path.Combine(_root, "pg14", "bin");
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "pg_dump"), [1]);
        File.WriteAllBytes(Path.Combine(root, "pg_restore"), [1]);

        Assert.True(PostgresToolRunner.CanUseDiscoveredRoot(root, requireGlobals: false));
        Assert.False(PostgresToolRunner.CanUseDiscoveredRoot(root, requireGlobals: true));
    }

    [Fact]
    public void Globals_success_diagnostics_are_always_discarded()
    {
        var result = PostgresToolRunner.SuppressGlobalsDiagnostic(new(10, "password hash material", TimeSpan.Zero));
        Assert.Equal(string.Empty, result.Diagnostic);
    }

    private async Task<(LocalBackupStorageProvider Storage, BackupArtifactReader Reader, BackupArtifactWriteResult Result)>
        WriteGlobalsAsync(byte[] sql, string name)
    {
        Directory.CreateDirectory(_root);
        var storage = new LocalBackupStorageProvider(new(_root));
        var protector = new BackupSecretProtector(DataProtectionProvider.Create($"globals-{Guid.NewGuid():N}"));
        var writer = new BackupArtifactWriter(protector);
        var reader = new BackupArtifactReader(protector);
        await using var source = new MemoryStream(sql, writable: false);
        var options = LogicalBackupEngine.CreateGlobalsArtifactOptions(16L * 1024 * 1024, _root);
        var result = await writer.WriteAsync(source, new($"globals/{name}", options), storage, CancellationToken.None);
        return (storage, reader, result);
    }

    private static ProducedArtifact Descriptor(string path, byte[] bytes, bool required, bool commitLast = false)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new(BackupArtifactKind.GlobalsSql, path, bytes.Length, bytes.Length, sha, sha,
            "application/octet-stream", required, null,
            _ => new ValueTask<Stream>(new MemoryStream(bytes, writable: false)), commitLast);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

internal static class GlobalsTestListExtensions
{
    public static int IndexOf(this IReadOnlyList<string> items, string value)
    {
        for (var index = 0; index < items.Count; index++) if (items[index] == value) return index;
        return -1;
    }
}
